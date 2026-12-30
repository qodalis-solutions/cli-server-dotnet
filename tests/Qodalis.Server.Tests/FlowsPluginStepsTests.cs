using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Services;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>A plugin's step provider whose list a test changes.</summary>
internal sealed class TestStepProvider(string pluginId, Func<IEnumerable<FlowStepType>> steps) : IFlowStepProvider
{
    public string PluginId => pluginId;

    public IEnumerable<FlowStepType> Steps => steps();
}

/// <summary>Steps from plugins: providers collected into the registry, wrong names, plugins that come and go (ported from the Node <c>flows-plugin-steps</c> tests).</summary>
public class FlowsPluginStepsTests
{
    private static FlowStepType Echo(string type = "acme.echo", bool inline = false) => new()
    {
        Type = type, Title = "Echo", Group = "acme", Ports = ["out"], Inline = inline,
        ConfigSchema = J("""{"type":"object","properties":{"text":{"type":"string","title":"Text","description":"What to echo"}},"required":["text"]}"""),
        OutputSchema = J("""{"type":"object","properties":{"said":{"type":"string"}}}"""),
        Execute = (ctx, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["said"] = $"echo {(string?)ctx.Config["text"]}" })),
    };

    /// <summary>The providers the "container" holds, and the plugin steps over a registry.</summary>
    private sealed class Plugins
    {
        public readonly List<IFlowStepProvider> Providers = [];
        public readonly RecordingLogger Logger = new();
        public FlowStepRegistry Registry = new();
        public FlowPluginSteps Steps;

        public Plugins(FlowStepRegistry? registry = null)
        {
            Registry = registry ?? new FlowStepRegistry();
            Steps = new FlowPluginSteps(Registry, FlowPluginSteps.FromProviders(() => Providers.ToList()), Logger);
        }
    }

    [Fact]
    public void AStepSharedByAProvider_AppearsInTheCatalogWithItsSchemaAndPorts_AndChangesTheSignature()
    {
        var p = new Plugins();
        FlowBuiltInSteps.Register(p.Registry);
        var before = p.Registry.Signature();
        Assert.False(p.Registry.Has("acme.echo"));
        p.Providers.Add(new TestStepProvider("acme", () => [Echo()]));
        p.Steps.Collect(strict: true);
        var entry = p.Registry.Catalog().Single(e => e.Type == "acme.echo");
        Assert.Equal("acme", entry.Plugin);
        Assert.Equal("acme", entry.Group);
        Assert.Equal(["out"], entry.Ports);
        Assert.True(entry.Available);
        Assert.Equal(["text"], ((JsonArray)entry.ConfigSchema["required"]!).Select(r => (string)r!));
        Assert.Equal("Text", (string?)entry.ConfigSchema["properties"]!["text"]!["title"]);
        Assert.Equal("What to echo", (string?)entry.ConfigSchema["properties"]!["text"]!["description"]);
        Assert.NotEqual(before, p.Registry.Signature());
    }

    [Theory]
    [InlineData("other.thing", "must start with acme\\.")]
    [InlineData("action.thing", "reserved prefix")]
    [InlineData("control.thing", "reserved prefix")]
    [InlineData("acme.Bad-name", "invalid name")]
    [InlineData("nodot", "<prefix>\\.<name>")]
    public async Task ATypeWithoutThePluginPrefix_WithAReservedPrefix_OrWithABadName_IsRefusedAtStart_NamingThePlugin(string type, string why)
    {
        var p = new Plugins();
        p.Providers.Add(new TestStepProvider("acme", () => [Echo(type)]));
        var starter = new FlowPluginStepsStarter(p.Steps, new QdEventBus());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => starter.StartAsync(CancellationToken.None));
        Assert.Contains("acme", ex.Message);
        Assert.Matches(why, ex.Message);
        Assert.False(p.Registry.Has(type));
    }

    [Fact]
    public void AWrongName_IsLeftOutAndLogged_WhenCollectedAgain_WithoutStrict()
    {
        var p = new Plugins();
        p.Providers.Add(new TestStepProvider("acme", () => [Echo("acme.fine"), Echo("acme.Bad-name")]));
        p.Steps.Collect();
        Assert.True(p.Registry.Has("acme.fine"));
        Assert.False(p.Registry.Has("acme.Bad-name"));
        Assert.Contains(p.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("acme") && e.Message.Contains("invalid name"));
    }

    [Theory]
    [InlineData("acme.echo", null)]
    [InlineData("jobs.trigger", null)]
    [InlineData("a1-b.x_Y9", null)]
    [InlineData("acme.echo", "other")]
    [InlineData("trigger.x", null)]
    [InlineData("Acme.echo", null)]
    [InlineData("acme.1abc", null)]
    [InlineData("acme.", null)]
    [InlineData(".echo", null)]
    public void TheNameRules_Match_PluginIdAndStepName(string type, string? pluginId)
    {
        var problem = FlowPluginSteps.StepNameProblem(type, pluginId);
        var ok = type is "acme.echo" or "jobs.trigger" or "a1-b.x_Y9" && pluginId == null;
        Assert.Equal(ok, problem == null);
    }

    [Theory]
    [InlineData("site.publish", "site", true)]
    [InlineData("site.page.unpublish", "site", true)]
    [InlineData("data.a.b.c", "data", true)]
    [InlineData("data.a.b.c.d", "data", false)]
    [InlineData("site.page.", "site", false)]
    [InlineData("site..x", "site", false)]
    [InlineData("site.page.Un-publish", "site", false)]
    [InlineData("site.1.x", "site", false)]
    [InlineData("other.page.unpublish", "site", false)]
    public void TheNameOfAPluginsStep_HasUpToThreeParts_JoinedByDots(string type, string pluginId, bool ok) =>
        Assert.Equal(ok, FlowPluginSteps.StepNameProblem(type, pluginId) == null);

    [Fact]
    public void AStepNameEndingInANewline_IsNotAValidName()
    {
        Assert.NotNull(FlowPluginSteps.StepNameProblem("acme.echo\n", "acme"));
        Assert.NotNull(FlowPluginSteps.StepNameProblem("ac\nme.echo", null));
    }

    [Fact]
    public async Task AFlowUsingAPluginStep_RunsItAndExposesItsOutputToTheNextStep_AProviderThatChangesItsListWorks_AndAHostStepToo()
    {
        var steps = new List<FlowStepType> { Echo() };
        var plugins = new Plugins();
        plugins.Providers.Add(new TestStepProvider("acme", () => steps));
        var env = new FlowsEnv(new FlowsEnvOptions { Register = r => plugins.Registry = r });
        plugins.Steps = new FlowPluginSteps(env.Registry, FlowPluginSteps.FromProviders(() => plugins.Providers), plugins.Logger);
        plugins.Steps.Collect(strict: true);
        env.Registry.Register(Echo("host.echo") with { Title = "Host echo" }, "host");
        var flow = await env.AddFlowAsync(Chain(
            S("say", "acme.echo", """{"text":"hi {{ trigger.input.who }}"}"""),
            S("host", "host.echo", """{"text":"{{ steps.say.output.said }}"}"""),
            S("keep", "control.set", """{"values":{"heard":"{{ steps.host.output.said }}"}}""")));
        var run = await env.AddRunAsync(flow, r => r with { Input = J("""{"who":"Ana"}"""), Trigger = J("""{"kind":"manual","input":{"who":"Ana"},"data":{"who":"Ana"}}""") });
        var done = await env.RunToEndAsync(run.Id);
        Assert.Equal(FlowRunStatuses.Completed, done.Status);
        Assert.Equal("echo echo hi Ana", (string?)done.State["vars"]!["heard"]);
        Assert.Equal("host", env.Registry.PluginOf("host.echo"));
    }

    [Fact]
    public async Task AStepAddedAfterPluginsChanged_AppearsWithoutARestart()
    {
        await using var bus = new QdEventBus();
        var p = new Plugins();
        var starter = new FlowPluginStepsStarter(p.Steps, bus);
        await starter.StartAsync(CancellationToken.None);
        Assert.False(p.Registry.Has("late.step"));
        p.Providers.Add(new TestStepProvider("late", () => [Echo("late.step")]));
        await bus.PublishAsync(FlowPluginStepsStarter.PluginsChangedEvent, new { });
        await WaitUntil(() => p.Registry.IsAvailable("late.step"));
        await starter.StopAsync(CancellationToken.None);
        // after stop the subscription is gone
        p.Providers.Add(new TestStepProvider("later", () => [Echo("later.step")]));
        await bus.PublishAsync(FlowPluginStepsStarter.PluginsChangedEvent, new { });
        await Task.Delay(50);
        Assert.False(p.Registry.Has("later.step"));
    }

    [Fact]
    public async Task AFlowWhosePluginStepIsGone_CannotBePublished_AndARunInFlightFailsTheStepWithStepUnavailable()
    {
        var plugins = new Plugins();
        var provider = new TestStepProvider("acme", () => [Echo()]);
        plugins.Providers.Add(provider);
        var env = new FlowsEnv();
        plugins.Steps = new FlowPluginSteps(env.Registry, FlowPluginSteps.FromProviders(() => plugins.Providers.ToList()), plugins.Logger);
        plugins.Steps.Collect(strict: true);
        var service = new FlowsService(new FlowsServiceOptions { Store = env.Raw, Registry = env.Registry, EventBus = env.Bus, HasPermission = _ => true, Settings = env.Settings, TimeProvider = env.Time });
        // a run that waits one second before the plugin step
        var waits = await env.AddFlowAsync(ChainWith(null, S("pause", "control.wait", """{"duration":"1s"}"""), S("say", "acme.echo", """{"text":"x"}""")), "waits");
        var later = await service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "later", Definition = Chain(S("say", "acme.echo", """{"text":"x"}""")) });
        var run = await env.AddRunAsync(waits);
        await env.Worker.TickAsync();
        await env.Drive(env.Worker.SettleAsync());
        Assert.Equal(FlowRunStatuses.Waiting, (await env.GetRunAsync(run.Id)).Status);

        plugins.Providers.Clear();
        plugins.Steps.Collect();
        var entry = env.Registry.Catalog().Single(s => s.Type == "acme.echo");
        Assert.False(entry.Available);
        Assert.Equal("the plugin acme is not installed", entry.UnavailableReason);
        var refused = await Assert.ThrowsAsync<FlowsException>(() => service.PublishAsync(FlowsService.SystemCaller, later.Id));
        Assert.Equal("invalid_definition", refused.Code);
        var issue = Assert.Single((JsonArray)refused.Details!["issues"]!).AsObject();
        Assert.Equal("unknown_type", (string?)issue["code"]);
        Assert.Equal("say", (string?)issue["nodeId"]);

        var done = await env.RunToEndAsync(run.Id);
        Assert.Equal(FlowRunStatuses.Failed, done.Status);
        Assert.Equal("step_unavailable", (string?)done.Error!["code"]);
        Assert.Equal("say", (string?)done.Error["nodeId"]);
        Assert.Contains("the plugin acme is not installed", (string?)done.Error["message"]);

        // it comes back with the plugin
        plugins.Providers.Add(provider);
        plugins.Steps.Collect();
        Assert.True(env.Registry.IsAvailable("acme.echo"));
        Assert.Null(env.Registry.Catalog().Single(s => s.Type == "acme.echo").UnavailableReason);
    }

    [Fact]
    public async Task ATypeThePluginNoLongerShares_IsRetiredWhileThePluginStaysAndTheOthersKeepWorking()
    {
        var shared = new List<FlowStepType> { Echo("acme.one"), Echo("acme.two") };
        var p = new Plugins();
        p.Providers.Add(new TestStepProvider("acme", () => shared));
        p.Steps.Collect(strict: true);
        shared.RemoveAt(1);
        p.Steps.Collect();
        Assert.True(p.Registry.IsAvailable("acme.one"));
        Assert.False(p.Registry.IsAvailable("acme.two"));
        var gone = p.Registry.Get("acme.two")!;
        var error = await Assert.ThrowsAsync<FlowStepException>(() => gone.Execute!(null!, CancellationToken.None));
        Assert.Equal("step_unavailable", error.Code);
        Assert.Equal("the plugin acme is not installed", error.Message);
        // shared again: available again
        shared.Add(Echo("acme.two"));
        p.Steps.Collect();
        Assert.True(p.Registry.IsAvailable("acme.two"));
    }

    [Fact]
    public async Task AnInlinePluginStep_CostsNoExtraTransaction()
    {
        async Task<int> Saves(bool inline)
        {
            var plugins = new Plugins();
            plugins.Providers.Add(new TestStepProvider("acme", () => [Echo(inline: inline)]));
            var env = new FlowsEnv();
            new FlowPluginSteps(env.Registry, FlowPluginSteps.FromProviders(() => plugins.Providers), plugins.Logger).Collect(strict: true);
            var flow = await env.AddFlowAsync(Chain(S("say", "acme.echo", """{"text":"x"}"""), S("done", "control.end")));
            var run = await env.AddRunAsync(flow);
            env.Store.ResetCalls();
            Assert.Equal(FlowRunStatuses.Completed, (await env.RunToEndAsync(run.Id)).Status);
            return env.Store.Count("SaveRunAsync");
        }
        var inlineSaves = await Saves(true);
        var plainSaves = await Saves(false);
        Assert.Equal(1, inlineSaves);
        Assert.True(plainSaves > inlineSaves);
    }

    [Fact]
    public void TwoProvidersOfOnePluginId_AreOnePlugin_AndTheirStepsAreMerged()
    {
        var p = new Plugins();
        p.Providers.Add(new TestStepProvider("acme", () => [Echo("acme.one")]));
        p.Providers.Add(new TestStepProvider("acme", () => [Echo("acme.two")]));
        p.Steps.Collect(strict: true);
        Assert.True(p.Registry.IsAvailable("acme.one"));
        Assert.True(p.Registry.IsAvailable("acme.two"));
        Assert.Equal("acme", p.Registry.PluginOf("acme.two"));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.ElapsedMilliseconds < timeoutMs, "the condition did not become true");
            await Task.Delay(5);
        }
    }
}

/// <summary>A code job that declares one parameter and records the values of each run.</summary>
internal sealed class ParamsJob : IQdJob
{
    public List<string?> Seen { get; } = [];

    public JsonArray? Params => (JsonArray)JsonNode.Parse("""[{"name":"n","type":"number","default":2},{"name":"who","type":"string","required":true}]""")!;

    public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
    {
        lock (Seen) Seen.Add(context.Params?.ToJsonString());
        return Task.CompletedTask;
    }
}

/// <summary>The steps of the messaging and jobs plugins through the real <c>AddFlows</c>, <c>AddMessaging</c> and <c>AddJob</c>.</summary>
public class FlowsPluginStepsIntegrationTests
{
    private static FlowStepContext Ctx(JsonObject config, string[] permissions, string key = "run1:mail:1", int? timeoutMs = null) => new()
    {
        Config = config,
        TimeoutMs = timeoutMs,
        Context = new FlowContext { Run = new FlowRunRef("run1", "corr"), Flow = new FlowRef("f1", "tell", 1) },
        IdempotencyKey = key,
        Caller = new QdPrincipal("flow:tell", "flow:tell", permissions),
        Flow = new FlowRef("f1", "tell", 1),
        RunId = "run1",
        NodeId = "mail",
    };

    private sealed class Server : IAsyncDisposable
    {
        public ConfigTestHost Host = null!;
        public readonly FakeProvider Provider = new("fake", MessageChannels.Email);
        public FlowsService Flows => Host.Service<FlowsService>();

        public static async Task<Server> StartAsync(bool jobs = false, bool messaging = false, Action<QdBuilder>? more = null)
        {
            var server = new Server();
            server.Host = await ConfigTestHost.StartAsync(qd =>
            {
                if (jobs)
                {
                    qd.AddJob(new DummyJob(), o => { o.Id = "nightly"; o.Name = "Nightly job"; });
                    // a run that is still running when a test looks at it, however long the machine took to get there (the host's stop cancels it)
                    qd.AddJob(new DummyJob(TimeSpan.FromMinutes(5)), o => { o.Id = "slow"; o.Name = "Slow job"; o.OverlapPolicy = JobOverlapPolicy.Queue; o.MaxConcurrentRuns = 1; });
                    // never ends in a test's time (the host's stop cancels it): a limit on the wait ends before it, however slow the machine is
                    qd.AddJob(new DummyJob(TimeSpan.FromMinutes(5)), o => { o.Id = "hang"; o.Name = "Hanging job"; o.MaxConcurrentRuns = 1; });
                    qd.AddJob(new DummyJob(fail: true), o => { o.Id = "broken"; o.Name = "Broken"; o.MaxRetries = 0; });
                    qd.AddJob(new ParamsJob(), o => { o.Id = "paramed"; o.Name = "Paramed"; o.MaxRetries = 0; });
                }
                if (messaging) qd.AddMessaging(o =>
                {
                    o.TickInterval = TimeSpan.Zero;
                    o.Secret = "test-secret";
                    o.AddProvider(server.Provider, 10);
                });
                more?.Invoke(qd);
                qd.AddFlows(s => s.WorkerIntervalMs = 20);
            });
            return server;
        }

        public async Task<FlowView> PublishAsync(string name, JsonObject definition, bool publish = true)
        {
            var flow = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = definition });
            if (publish) await Flows.PublishAsync(FlowsService.SystemCaller, flow.Id);
            return flow;
        }

        public async Task<FlowRunView> RunAsync(string name, JsonNode? input = null, bool draft = false)
        {
            var id = await Flows.StartRunAsync(name, new FlowRunRequest { Input = input, Draft = draft }, FlowsService.SystemCaller);
            return await Flows.WaitForRunAsync(FlowsService.SystemCaller, id, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static JsonObject Perms(params string[] p) => J($$"""{"permissions":[{{string.Join(",", p.Select(x => $"\"{x}\""))}}]}""");

    [Fact]
    public async Task TheStepsOfMessagingAndJobs_AreInTheCatalog_WithTheirPluginIds()
    {
        await using var s = await Server.StartAsync(jobs: true, messaging: true);
        var catalog = s.Host.Service<FlowStepRegistry>().Catalog().ToDictionary(e => e.Type);
        var send = catalog["messaging.send"];
        Assert.Equal("messaging", send.Plugin);
        Assert.Equal(["messaging:send"], send.RequiredPermissions);
        Assert.Equal(["out"], send.Ports);
        Assert.True(send.Available);
        Assert.Equal(["channel", "to"], ((JsonArray)send.ConfigSchema["required"]!).Select(r => (string)r!));
        var trigger = catalog["jobs.trigger"];
        Assert.Equal("jobs", trigger.Plugin);
        Assert.Equal(["jobs:manage"], trigger.RequiredPermissions);
        Assert.Equal(["job"], ((JsonArray)trigger.ConfigSchema["required"]!).Select(r => (string)r!));
        Assert.Equal("flows", catalog["action.http"].Plugin);
    }

    [Fact]
    public async Task WithoutMessagingOrJobs_ThereAreNoSuchSteps()
    {
        await using var s = await Server.StartAsync();
        var registry = s.Host.Service<FlowStepRegistry>();
        Assert.False(registry.Has("messaging.send"));
        Assert.False(registry.Has("jobs.trigger"));
    }

    [Fact]
    public async Task MessagingSend_QueuesAMessageThroughTheRealMessagingPlugin_EndToEnd_WithTheOutputMessageId()
    {
        await using var s = await Server.StartAsync(messaging: true);
        var definition = ChainWith(Perms("messaging:send"),
            S("mail", "messaging.send", """{"channel":"email","to":"{{ trigger.input.to }}","subject":"Hello {{ trigger.input.name }}","body":"line one\nline two"}"""),
            S("keep", "control.set", """{"values":{"id":"{{ steps.mail.output.messageId }}"}}"""));
        var validation = await s.Flows.ValidateAsync(FlowsService.SystemCaller, (await s.PublishAsync("tell", definition, publish: false)).Id);
        Assert.True(validation.Valid, string.Join("; ", validation.Issues.Select(i => i.Message)));
        await s.Flows.PublishAsync(FlowsService.SystemCaller, "tell");
        var finished = await s.RunAsync("tell", J("""{"to":"ana@example.com","name":"Ana"}"""));
        Assert.Equal(FlowRunStatuses.Completed, finished.Status);
        var id = (string)finished.State["vars"]!["id"]!;
        await s.Host.Service<MessagingService>().TickAsync();
        var sent = Assert.Single(s.Provider.Sent);
        Assert.Equal("Hello Ana", sent.Subject);
        Assert.Equal("line one\nline two", sent.Text);
        Assert.Equal(["ana@example.com"], sent.To);
        Assert.Equal(id, (await s.Host.Service<IMessagingStore>().GetMessageAsync(id))!.Id);
    }

    [Fact]
    public async Task MessagingSend_FailsWithPermissionDenied_WhenTheFlowDoesNotGrantMessagingSend_AndAMessagingErrorIsConfigErrorOrStepError()
    {
        await using var s = await Server.StartAsync(messaging: true);
        await s.PublishAsync("nogrant", Chain(S("mail", "messaging.send", """{"channel":"email","to":"a@example.com","subject":"s","body":"b"}""")), publish: false);
        var draft = await s.RunAsync("nogrant", draft: true);
        Assert.Equal(FlowRunStatuses.Failed, draft.Status);
        Assert.Equal("permission_denied", (string?)draft.Error!["code"]);
        Assert.Equal("mail", (string?)draft.Error["nodeId"]);

        await s.PublishAsync("badto", ChainWith(Perms("messaging:send"), S("mail", "messaging.send", """{"channel":"email","to":"nope","subject":"s","body":"b"}""")));
        var bad = await s.RunAsync("badto");
        Assert.Equal(FlowRunStatuses.Failed, bad.Status);
        Assert.Equal("config_error", (string?)bad.Error!["code"]);
    }

    [Fact]
    public async Task MessagingSend_TheIdempotencyKeyReachesMessaging_TheSameStepKeySendsOnce()
    {
        await using var s = await Server.StartAsync(messaging: true);
        var step = s.Host.Service<IEnumerable<IFlowStepProvider>>().OfType<MessagingFlowSteps>().Single().Steps.Single();
        var ctx = Ctx(J("""{"channel":"email","to":"a@example.com","subject":"s","body":"b"}"""), ["messaging:send"]);
        var first = Assert.IsType<FlowStepNext>(await step.Execute!(ctx, CancellationToken.None));
        var again = Assert.IsType<FlowStepNext>(await step.Execute!(ctx, CancellationToken.None));
        Assert.Equal((string?)first.Output!["messageId"], (string?)again.Output!["messageId"]);
        await s.Host.Service<MessagingService>().TickAsync();
        Assert.Single(s.Provider.Sent);
        var refused = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(ctx.Config, [], "other"), CancellationToken.None));
        Assert.Equal("step_error", refused.Code);
    }

    [Fact]
    public async Task JobsTrigger_StartsTheJobAndReturnsItsRunId_ByIdOrByName_AnUnknownJobIsConfigError_PermissionDeniedWithoutJobsManage()
    {
        await using var s = await Server.StartAsync(jobs: true);
        await s.PublishAsync("kick", ChainWith(Perms("jobs:manage"), S("go", "jobs.trigger", """{"job":"nightly"}""")));
        var finished = await s.RunAsync("kick");
        Assert.Equal(FlowRunStatuses.Completed, finished.Status);
        var steps = (await s.Flows.StepsAsync(FlowsService.SystemCaller, finished.Id)).Items;
        var runId = (string?)steps.Single(x => x.NodeId == "go").Output!["runId"];
        Assert.False(string.IsNullOrEmpty(runId));
        var storage = s.Host.Service<IQdJobStorageProvider>();
        Assert.Contains(runId, (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = ["nightly"], Limit = 5 })).Items.Select(e => e.Id));

        await s.PublishAsync("byname", ChainWith(Perms("jobs:manage"), S("go", "jobs.trigger", """{"job":"Nightly job"}""")));
        Assert.Equal(FlowRunStatuses.Completed, (await s.RunAsync("byname")).Status);

        await s.PublishAsync("ghost", ChainWith(Perms("jobs:manage"), S("go", "jobs.trigger", """{"job":"nope"}""")));
        var ghost = await s.RunAsync("ghost");
        Assert.Equal("config_error", (string?)ghost.Error!["code"]);
        Assert.Equal("go", (string?)ghost.Error["nodeId"]);
        Assert.Equal("unknown job: nope", (string?)ghost.Error["message"]);

        await s.PublishAsync("nogrant", Chain(S("go", "jobs.trigger", """{"job":"nightly"}""")), publish: false);
        var denied = await s.RunAsync("nogrant", draft: true);
        Assert.Equal("permission_denied", (string?)denied.Error!["code"]);
    }

    [Fact]
    public async Task JobsTrigger_ARunThatIsOnlyQueued_HasNoRunIdYet_AndSaysQueued()
    {
        await using var s = await Server.StartAsync(jobs: true);
        var step = s.Host.Service<IEnumerable<IFlowStepProvider>>().OfType<JobsFlowSteps>().Single().Steps.Single();
        var ctx = Ctx(J("""{"job":"slow"}"""), ["jobs:manage"]);
        var first = Assert.IsType<FlowStepNext>(await step.Execute!(ctx, CancellationToken.None));
        Assert.False(string.IsNullOrEmpty((string?)first.Output!["runId"]));
        var second = Assert.IsType<FlowStepNext>(await step.Execute!(ctx, CancellationToken.None));
        Assert.Null(second.Output!["runId"]);
        Assert.True((bool)second.Output["queued"]!);
        // an unknown job straight through the step
        var unknown = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(J("""{"job":"missing"}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal("config_error", unknown.Code);
    }

    [Fact]
    public async Task TheCatalogListsJobsTriggerWithItsGroupTitleAndSettings()
    {
        await using var s = await Server.StartAsync(jobs: true, messaging: true);
        var catalog = s.Host.Service<FlowStepRegistry>().Catalog().ToDictionary(e => e.Type);
        var job = catalog["jobs.trigger"];
        Assert.Equal("Jobs", job.Group);
        Assert.Equal("Trigger a job", job.Title);
        Assert.True(job.Available);
        Assert.Equal(["jobs:manage"], job.RequiredPermissions);
        Assert.False(string.IsNullOrEmpty(job.Icon));
        Assert.False(string.IsNullOrEmpty(job.Description));
        var properties = (JsonObject)job.ConfigSchema["properties"]!;
        Assert.Equal("string", (string?)properties["job"]!["type"]);
        Assert.Equal("job", (string?)properties["job"]!["format"]);
        Assert.Equal("object", (string?)properties["params"]!["type"]);
        Assert.Equal("boolean", (string?)properties["wait"]!["type"]);
        Assert.False((bool)properties["wait"]!["default"]!);
        Assert.Equal(["job"], ((JsonArray)job.ConfigSchema["required"]!).Select(r => (string)r!));
        Assert.Equal("Messaging", catalog["messaging.send"].Group);
        Assert.False(catalog.ContainsKey("demo.nothing"));
    }

    private static JsonObject TriggerFlow(string job, bool wait) => ChainWith(Perms("jobs:manage"),
        S("run", "jobs.trigger", $$"""{"job":"{{job}}","wait":{{(wait ? "true" : "false")}}}"""),
        S("done", "control.end", """{"output":{"runId":"{{ steps.run.output.runId }}","status":"{{ coalesce(steps.run.output.status, \"started\") }}"}}"""));

    [Fact]
    public async Task AFlowUsingJobsTriggerStartsARealJob_WithWaitItFollowsTheRun_AndAFailingJobFailsTheStep()
    {
        await using var s = await Server.StartAsync(jobs: true);
        var dummy = s.Host.Service<IQdJobScheduler>().Jobs["nightly"];
        await s.PublishAsync("start-nightly", TriggerFlow("nightly", false));
        var started = await s.RunAsync("start-nightly");
        Assert.Equal(FlowRunStatuses.Completed, started.Status);
        await WaitUntilAsync(() => ((DummyJob)dummy.Job).CallCount == 1);
        await s.PublishAsync("wait-nightly", TriggerFlow("Nightly job", true));
        var waited = await s.RunAsync("wait-nightly");
        Assert.Equal(FlowRunStatuses.Completed, waited.Status);
        Assert.Equal("completed", (string?)waited.Output!["status"]);
        Assert.Equal(2, ((DummyJob)dummy.Job).CallCount);

        await s.PublishAsync("wait-broken", TriggerFlow("broken", true));
        var failed = await s.RunAsync("wait-broken");
        Assert.Equal(FlowRunStatuses.Failed, failed.Status);
        Assert.Equal("step_error", (string?)failed.Error!["code"]);
        Assert.Contains("the job Broken failed: boom", (string?)failed.Error["message"]);
        // The step's own output stays readable on the error branch
        var row = (await s.Flows.StepsAsync(FlowsService.SystemCaller, failed.Id)).Items.Single(x => x.NodeId == "run");
        Assert.Equal("failed", row.Status);
        Assert.Equal("failed", (string?)row.Output!["status"]);
    }

    private static FlowStepType Step(Server s) => s.Host.Service<IEnumerable<IFlowStepProvider>>().OfType<JobsFlowSteps>().Single().Steps.Single();

    [Fact]
    public async Task JobsTrigger_WithWait_AnswersTheRunIdAndItsStatus_WithoutWaitJustTheRunId()
    {
        await using var s = await Server.StartAsync(jobs: true);
        var step = Step(s);
        var waited = Assert.IsType<FlowStepNext>(await step.Execute!(Ctx(J("""{"job":"nightly","wait":true}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal("completed", (string?)waited.Output!["status"]);
        var storage = s.Host.Service<IQdJobStorageProvider>();
        var run = (await storage.QueryExecutionsAsync(new JobExecutionQuery { JobIds = ["nightly"], Limit = 5 })).Items.Single(e => e.Id == (string?)waited.Output["runId"]);
        Assert.Equal(JobExecutionStatus.Completed, run.Status);
        var plain = Assert.IsType<FlowStepNext>(await step.Execute!(Ctx(J("""{"job":"nightly"}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.False(string.IsNullOrEmpty((string?)plain.Output!["runId"]));
        Assert.Null(plain.Output["status"]);
    }

    [Fact]
    public async Task JobsTrigger_WithWait_AJobThatFailsOrTimesOutFailsTheStepWithItsStatus_TheStepsTimeLimitEndsTheWait()
    {
        await using var s = await Server.StartAsync(jobs: true);
        var step = Step(s);
        var failed = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(J("""{"job":"broken","wait":true}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal("step_error", failed.Code);
        Assert.Equal("the job Broken failed: boom", failed.Message);
        Assert.Equal("failed", (string?)failed.Output!["status"]);
        Assert.False(string.IsNullOrEmpty((string?)failed.Output["runId"]));
        // a job that does not end: a limit of 1.5 s ends the wait (long enough for the run to start on a busy machine), and the output still names the run
        var limited = Ctx(J("""{"job":"hang","wait":true}"""), ["jobs:manage"], timeoutMs: 1500);
        var timedOut = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(limited, CancellationToken.None));
        Assert.Equal("step_error", timedOut.Code);
        Assert.Equal("the run of Hanging job did not finish in time", timedOut.Message);
        Assert.False(string.IsNullOrEmpty((string?)timedOut.Output!["runId"]));
        // a cancelled flow run stops the wait without a step error
        using var cts = new CancellationTokenSource(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step.Execute!(Ctx(J("""{"job":"slow","wait":true}"""), ["jobs:manage"], timeoutMs: 20_000), cts.Token));
        // the cancelled wait leaves the run alone: it is still running (the host's stop ends it)
        Assert.Equal(1, s.Host.Service<IQdJobScheduler>().Jobs["slow"].ActiveRuns);
    }

    /// <summary>A job that runs until the test lets it end: what the queue tests hold a run open with (a timed job would have to outlast a busy machine).</summary>
    private sealed class GatedJob : IQdJob
    {
        private readonly SemaphoreSlim _gate = new(0);

        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken) => _gate.WaitAsync(cancellationToken);

        /// <summary>Lets <paramref name="runs"/> runs end (a run that starts later passes at once while permits are left).</summary>
        public void Release(int runs) => _gate.Release(runs);
    }

    [Fact]
    public async Task JobsTrigger_WithWait_AQueuedRunIsFollowedWhenItStarts_WithoutWaitItAnswersQueued()
    {
        var gate = new GatedJob();
        await using var s = await Server.StartAsync(jobs: true, more: qd => qd.AddJob(gate, o => { o.Id = "gated"; o.Name = "Gated job"; o.OverlapPolicy = JobOverlapPolicy.Queue; o.MaxConcurrentRuns = 1; o.MaxRetries = 0; }));
        var step = Step(s);
        var first = Assert.IsType<FlowStepNext>(await step.Execute!(Ctx(J("""{"job":"gated"}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.False(string.IsNullOrEmpty((string?)first.Output!["runId"]));
        // the first run holds the only slot until the gate lets it end, however long the machine takes to get here
        var queued = Assert.IsType<FlowStepNext>(await step.Execute!(Ctx(J("""{"job":"gated","wait":false}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.True((bool)queued.Output!["queued"]!);
        // with wait the step follows a run that starts after the first one ended: it can only end once the gate lets the runs through
        var waiting = step.Execute!(Ctx(J("""{"job":"gated","wait":true}"""), ["jobs:manage"], timeoutMs: 20_000), CancellationToken.None);
        gate.Release(10);
        var waited = Assert.IsType<FlowStepNext>(await waiting);
        Assert.Equal("completed", (string?)waited.Output!["status"]);
        Assert.NotEqual((string?)first.Output["runId"], (string?)waited.Output["runId"]);
    }

    [Fact]
    public async Task JobsTrigger_Params_AreCheckedAgainstTheJobsOwnList_AWrongValueIsConfigError_TheDefaultsFillTheRest()
    {
        await using var s = await Server.StartAsync(jobs: true);
        var step = Step(s);
        var job = (ParamsJob)s.Host.Service<IQdJobScheduler>().Jobs["paramed"].Job;
        var ok = Assert.IsType<FlowStepNext>(await step.Execute!(Ctx(J("""{"job":"paramed","wait":true,"params":{"who":"Ana"}}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal("completed", (string?)ok.Output!["status"]);
        Assert.Equal(["""{"n":2,"who":"Ana"}"""], job.Seen);
        var wrong = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(J("""{"job":"paramed","params":{"who":"Ana","n":"x"}}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal(("config_error", "n must be of type number"), (wrong.Code, wrong.Message));
        var unknown = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(J("""{"job":"paramed","params":{"who":"Ana","nope":1}}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal(("config_error", "nope is not a parameter"), (unknown.Code, unknown.Message));
        var missing = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(J("""{"job":"paramed","params":{}}"""), ["jobs:manage"]), CancellationToken.None));
        Assert.Equal(("config_error", "who is required"), (missing.Code, missing.Message));
        Assert.Single(job.Seen);
        // through a flow: the templates of params are rendered by the engine before the step sees them
        await s.PublishAsync("pass", ChainWith(Perms("jobs:manage"), S("run", "jobs.trigger", """{"job":"paramed","wait":true,"params":{"n":"{{ trigger.input.n }}","who":"{{ trigger.input.who }}"}}""")));
        Assert.Equal(FlowRunStatuses.Completed, (await s.RunAsync("pass", J("""{"n":9,"who":"Bo"}"""))).Status);
        Assert.Equal("""{"n":9,"who":"Bo"}""", job.Seen[^1]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.ElapsedMilliseconds < timeoutMs, "the condition did not become true");
            await Task.Delay(5);
        }
    }
}
