using Microsoft.AspNetCore.Hosting;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>What the step tests share: a step context, a host with a few commands and the assertions on a failing step.</summary>
internal static class FlowsStepsHelpers
{
    public static FlowStepContext Ctx(JsonObject config, string[]? permissions = null, JsonNode? trigger = null, string correlationId = "corr-1", int hops = 0, string flowName = "my-flow", int? timeoutMs = null, string runId = "run-1") => new()
    {
        Config = config,
        Context = new FlowContext
        {
            Trigger = trigger ?? JsonNode.Parse("""{"kind":"manual","input":{},"data":{}}"""),
            Run = new FlowRunRef(runId, correlationId, hops),
            Flow = new FlowRef("flow-1", flowName, 1),
        },
        IdempotencyKey = "run-1:n:1",
        TimeoutMs = timeoutMs,
        Caller = new QdPrincipal($"flow:{flowName}", $"flow:{flowName}", permissions ?? []),
        Now = () => new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
        Flow = new FlowRef("flow-1", flowName, 1),
        RunId = runId,
        NodeId = "n",
    };

    public static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    public static async Task<FlowStepException> Fails(Task<FlowStepResult> task) => await Assert.ThrowsAsync<FlowStepException>(() => task);

    public static JsonObject Output(FlowStepResult result)
    {
        var next = Assert.IsType<FlowStepNext>(result);
        Assert.Equal("out", next.Port);
        return Assert.IsType<JsonObject>(next.Output);
    }

    /// <summary>A server with the commands the step tests run: <c>echo</c>, <c>who</c>, <c>secret</c> (needs <c>secret:read</c>) and <c>boom</c> (throws).</summary>
    public static async Task<(ConfigTestHost Host, List<string> Ran)> CommandServerAsync(Action<QdBuilder>? extra = null)
    {
        var ran = new List<string>();
        var host = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AddProcessor(new PluginTestProcessor("echo", (c, _) => { ran.Add($"echo {c.Value}"); return Task.FromResult(c.Value ?? ""); }) { AcceptsRawInput = true });
            qd.AddProcessor(new PluginTestProcessor("who", (_, _) => { ran.Add("who"); return Task.FromResult(QdCallerScope.Current?.UserId ?? "nobody"); }));
            qd.AddProcessor(new PluginTestProcessor("secret", (_, _) => { ran.Add("secret"); return Task.FromResult("the secret"); }) { RequiredPermissions = ["secret:read"] });
            qd.AddProcessor(new PluginTestProcessor("boom", (_, _) => { ran.Add("boom"); throw new InvalidOperationException("it broke: " + new string('x', 3000)); }));
            extra?.Invoke(qd);
        });
        return (host, ran);
    }
}

/// <summary>A notifications service that records what it is given (the last notification of a key wins).</summary>
internal sealed class FlowsFakeNotifications : IQdNotifications
{
    public List<QdNotificationInput> Calls { get; } = [];
    public Dictionary<string, QdNotificationInput> ByKey { get; } = [];
    public Func<QdNotificationInput, Exception?>? Refuse { get; set; }

    public QdNotification Notify(QdNotificationInput input)
    {
        if (Refuse?.Invoke(input) is { } error) throw error;
        lock (Calls)
        {
            Calls.Add(input);
            ByKey[input.Key] = input;
        }
        return null!;
    }

    public bool Resolve(string key) => false;

    public int ResolveMissing(string prefix, IEnumerable<string> keep) => 0;

    public QdNotification? Get(string key) => null;
}

/// <summary>The four <c>action.*</c> executors, and the registry wiring of their dependencies (ported from the Node <c>flows-steps</c> tests).</summary>
public sealed class FlowsStepsTests
{
    private static FlowStepContext Ctx(JsonObject config, string[]? permissions = null, JsonNode? trigger = null, string correlationId = "corr-1", int hops = 0, string flowName = "my-flow", int? timeoutMs = null, string runId = "run-1") =>
        FlowsStepsHelpers.Ctx(config, permissions, trigger, correlationId, hops, flowName, timeoutMs, runId);

    private static JsonObject J(string json) => FlowsStepsHelpers.J(json);

    private static Task<FlowStepException> Fails(Task<FlowStepResult> task) => FlowsStepsHelpers.Fails(task);

    private static JsonObject Output(FlowStepResult result) => FlowsStepsHelpers.Output(result);

    private static readonly string[] ExecuteOnly = ["commands:execute"];

    // ------------------------------------------------------------------ action.command

    [Fact]
    public async Task ActionCommand_ReturnsExitCodeOutputsAndText()
    {
        var (host, _) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var step = FlowActionSteps.Command(host.Service<ICliPluginCommandExecutor>());
        var output = Output(await step(Ctx(J("""{"command":"echo hello"}"""), ExecuteOnly), default));
        Assert.Equal(0, (int?)output["exitCode"]);
        Assert.Equal("hello", (string?)output["text"]);
        Assert.IsType<JsonArray>(output["outputs"]);
    }

    [Fact]
    public async Task ActionCommand_FailsWithPermissionDeniedWhenTheFlowLacksTheCommandsPermission_AndTheCommandDoesNotRun()
    {
        var (host, ran) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var step = FlowActionSteps.Command(host.Service<ICliPluginCommandExecutor>());
        var err = await Fails(step(Ctx(J("""{"command":"secret"}"""), ExecuteOnly), default));
        Assert.Equal("permission_denied", err.Code);
        Assert.Contains("secret:read", err.Message);
        var none = await Fails(step(Ctx(J("""{"command":"echo x"}"""), []), default));
        Assert.Equal("permission_denied", none.Code);
        Assert.Contains("commands:execute", none.Message);
        Assert.Empty(ran);
        var granted = Output(await step(Ctx(J("""{"command":"secret"}"""), ["commands:execute", "secret:*"]), default));
        Assert.Equal("the secret", (string?)granted["text"]);
    }

    [Fact]
    public async Task ActionCommand_ANonZeroExitIsCommandFailedWithTheTextFirst2000CharactersAndKeepsTheOutput()
    {
        var (host, _) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var err = await Fails(FlowActionSteps.Command(host.Service<ICliPluginCommandExecutor>())(Ctx(J("""{"command":"boom"}"""), ExecuteOnly), default));
        Assert.Equal("command_failed", err.Code);
        Assert.Equal(2000, err.Message.Length);
        Assert.Contains("it broke", err.Message);
        var output = Assert.IsType<JsonObject>(err.Output);
        Assert.Equal(1, (int?)output["exitCode"]);
        Assert.True(((string)output["text"]!).Length > 2000);
    }

    [Fact]
    public async Task ActionCommand_AnUnknownCommandIsCommandFailedToo_ARefusalIsNeverTakenForTheOutputOfACommand()
    {
        var (host, _) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var err = await Fails(FlowActionSteps.Command(host.Service<ICliPluginCommandExecutor>())(Ctx(J("""{"command":"nonesuch"}"""), ExecuteOnly), default));
        Assert.Equal("command_failed", err.Code);
    }

    [Fact]
    public async Task ActionCommand_TheCommandSeesTheFlowAsItsCaller()
    {
        var (host, _) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var output = Output(await FlowActionSteps.Command(host.Service<ICliPluginCommandExecutor>())(Ctx(J("""{"command":"who"}"""), ExecuteOnly, flowName: "nightly"), default));
        Assert.Equal("flow:nightly", (string?)output["text"]);
    }

    // ------------------------------------------------------------------ action.http

    private sealed record Seen(string Method, string Path, Dictionary<string, string> Headers, string Body);

    private sealed class HttpFixture : IAsyncLifetime
    {
        public WebApplication App = null!;
        public string Base = null!;
        public Seen? Last;

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            App = builder.Build();
            App.Run(async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                Last = new Seen(ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString,
                    ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), await reader.ReadToEndAsync());
                switch (ctx.Request.Path.Value)
                {
                    case "/json":
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync("""{"kind":"ok","n":1}""");
                        break;
                    case "/warn":
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync("""{"level":"warn"}""");
                        break;
                    case "/slow":
                        await Task.Delay(400, ctx.RequestAborted);
                        await ctx.Response.WriteAsync("late");
                        break;
                    case "/big":
                        ctx.Response.ContentType = "text/plain";
                        await ctx.Response.WriteAsync(new string('x', 300 * 1024));
                        break;
                    case "/fail":
                        ctx.Response.StatusCode = 500;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync("""{"error":"down"}""");
                        break;
                    case "/down":
                        ctx.Response.StatusCode = 503;
                        await ctx.Response.WriteAsync("down");
                        break;
                    default:
                        ctx.Response.StatusCode = 404;
                        await ctx.Response.WriteAsync("no");
                        break;
                }
            });
            await App.StartAsync();
            Base = App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        }

        public async Task DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> HttpStep(IReadOnlyList<string>? allowedHosts = null, bool guarded = false) =>
        FlowActionSteps.Http(new FlowHttpDeps { Action = new HttpActionDeps { AllowPrivate = !guarded }, AllowedHosts = () => allowedHosts ?? [] });

    private static async Task<HttpFixture> StartHttpAsync()
    {
        var fixture = new HttpFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    [Fact]
    public async Task ActionHttp_RefusesAPrivateAddressThroughTheRealGuard_AndAHostOutsideHttpAllowedHosts()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        var real = HttpStep(guarded: true);
        Assert.Equal("http_blocked", (await Fails(real(Ctx(J($$"""{"url":"{{http.Base}}/json"}""")), default))).Code);
        Assert.Equal("http_blocked", (await Fails(real(Ctx(J("""{"url":"http://169.254.169.254/latest"}""")), default))).Code);
        Assert.Equal("http_blocked", (await Fails(real(Ctx(J("""{"url":"file:///etc/passwd"}""")), default))).Code);
        var notAllowed = await Fails(HttpStep(["api.example.com"])(Ctx(J($$"""{"url":"{{http.Base}}/json"}""")), default));
        Assert.Equal("http_blocked", notAllowed.Code);
        Assert.Contains("not allowed", notAllowed.Message);
        Assert.Equal("http_blocked", (await Fails(HttpStep(["*.example.com"])(Ctx(J("""{"url":"https://example.com/"}""")), default))).Code);
    }

    [Fact]
    public async Task ActionHttp_SendsTheMethodHeadersTheIdempotencyKeyAndAJsonBody()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        var output = Output(await HttpStep()(Ctx(J($$$"""{"method":"post","url":"{{{http.Base}}}/json","headers":{"X-One":"a","X-Num":5},"body":{"a":[1,2]}}""")), default));
        Assert.Equal("POST", http.Last!.Method);
        Assert.Equal("""{"a":[1,2]}""", http.Last.Body);
        Assert.Equal("run-1:n:1", http.Last.Headers["idempotency-key"]);
        Assert.StartsWith("application/json", http.Last.Headers["content-type"]);
        Assert.Equal("a", http.Last.Headers["x-one"]);
        Assert.Equal("5", http.Last.Headers["x-num"]);
        Assert.Equal(200, (int?)output["status"]);
        Assert.Equal("ok", (string?)output["body"]!["kind"]);
        Assert.Equal(1, (int?)output["body"]!["n"]);
    }

    [Fact]
    public async Task ActionHttp_SendsATextBodyAsItIsAndNoBodyForNull()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        await HttpStep()(Ctx(J($$"""{"method":"PUT","url":"{{http.Base}}/json","body":"plain text"}""")), default);
        Assert.Equal("PUT", http.Last!.Method);
        Assert.Equal("plain text", http.Last.Body);
        await HttpStep()(Ctx(J($$"""{"method":"POST","url":"{{http.Base}}/json","body":null}""")), default);
        Assert.Equal("", http.Last.Body);
    }

    [Fact]
    public async Task ActionHttp_ParsesAJsonAnswerAndFailsOnAStatusOutsideExpectStatus_KeepingTheAnswerAsTheErrorOutput()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        var ok = Output(await HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/json"}""")), default));
        Assert.Contains("json", (string)ok["headers"]!["content-type"]!);
        var err = await Fails(HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/fail"}""")), default));
        Assert.Equal("http_status", err.Code);
        Assert.Equal("HTTP 500", err.Message);
        var output = Assert.IsType<JsonObject>(err.Output);
        Assert.Equal(500, (int?)output["status"]);
        Assert.Equal("down", (string?)output["body"]!["error"]);
        Assert.Equal(500, (int?)Output(await HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/fail","expectStatus":["5xx"]}""")), default))["status"]);
        Assert.Equal(404, (int?)Output(await HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/nope","expectStatus":[404]}""")), default))["status"]);
    }

    [Fact]
    public async Task ActionHttp_MarksALongAnswerTruncated()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        var output = Output(await HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/big"}""")), default));
        Assert.True((bool?)output["truncated"]);
        Assert.True(((string)output["body"]!).Length <= 256 * 1024);
    }

    [Fact]
    public async Task ActionHttp_ThePolicyTimeoutOfTheNodeReachesTheCall()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        var err = await Fails(HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/slow"}"""), timeoutMs: 50), default));
        Assert.Equal("http_error", err.Code);
        Assert.Contains("timed out", err.Message);
        Assert.Equal("late", (string?)Output(await HttpStep()(Ctx(J($$"""{"url":"{{http.Base}}/slow"}"""), timeoutMs: 5000), default))["body"]);
    }

    [Fact]
    public async Task ActionHttp_ANetworkFailureIsHttpError()
    {
        var http = await StartHttpAsync();
        await using var _ = new Dispose(http);
        // A port nothing listens on: taken from the system and released
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var dead = $"http://127.0.0.1:{port}/";
        Assert.Equal("http_error", (await Fails(HttpStep()(Ctx(J($$"""{"url":"{{dead}}"}""")), default))).Code);
    }

    // ------------------------------------------------------------------ action.publishEvent

    private static (QdEventBus Bus, EventRecorder Seen, Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Step) PublishSetup(params (string Type, string Permission)[] declared)
    {
        var catalog = new QdEventCatalog();
        if (declared.Length > 0) catalog.Add("test", declared.Select(d => new QdEventDeclaration(d.Type, d.Type, "Test", null, QdEventPolicy.Fields("n"), Publishable: true, Audience: QdEventAudienceSpec.WithPermission(d.Permission))));
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
        return (bus, new EventRecorder(bus), FlowActionSteps.PublishEvent(bus, catalog));
    }

    [Fact]
    public async Task ActionPublishEvent_PublishesWithSourceFlowsTheCorrelationOfTheRunAndHopsPlusOne_TheCauseIsTheTriggerEventOfAnEventStartedRun()
    {
        var (_, seen, step) = PublishSetup();
        var result = Output(await step(Ctx(J("""{"event":"shop:checked","data":{"id":7}}"""), correlationId: "chain-9", hops: 2, trigger: J("""{"kind":"event","event":"shop:order","id":"ev-1","data":{}}""")), default));
        var e = Assert.Single(seen.Events);
        Assert.Equal("shop:checked", e.Type);
        Assert.Equal("flows", e.Source);
        Assert.Equal("chain-9", e.CorrelationId);
        Assert.Equal("ev-1", e.CausationId);
        Assert.Equal(3, e.Hops);
        Assert.Equal(7, ((JsonElement)e.Data["id"]!).GetInt32());
        Assert.True(e.Audience.Internal); // an undeclared type is internal
        Assert.Equal(e.Id, (string?)result["id"]);
    }

    [Fact]
    public async Task ActionPublishEvent_HasNoCauseForAManualOrScheduleRunAndDefaultsDataToEmpty()
    {
        var (_, seen, step) = PublishSetup();
        await step(Ctx(J("""{"event":"a:b"}""")), default);
        await step(Ctx(J("""{"event":"a:b"}"""), trigger: J("""{"kind":"schedule","scheduledAt":"x"}""")), default);
        Assert.All(seen.Events, e => Assert.Null(e.CausationId));
        var first = seen.Events.First();
        Assert.Empty(first.Data);
        Assert.Equal(1, first.Hops);
    }

    [Fact]
    public async Task ActionPublishEvent_TakesTheAudienceFromTheCatalogEntryOfADeclaredType()
    {
        var (_, seen, step) = PublishSetup(("jobs:done", "jobs:read"));
        await step(Ctx(J("""{"event":"jobs:done"}""")), default);
        await step(Ctx(J("""{"event":"free:event"}""")), default);
        var events = seen.Events.ToList();
        Assert.Equal(new QdEventAudience("jobs:read"), events[0].Audience);
        Assert.True(events[1].Audience.Internal);
    }

    [Fact]
    public async Task ActionPublishEvent_TakesTheServersTime_AndAnOverLimitEventFailsTheStepWithInvalidEvent()
    {
        var (_, seen, step) = PublishSetup();
        var before = DateTime.UtcNow;
        await step(Ctx(J("""{"event":"shop:checked","data":{"timestamp":"2001-01-01T00:00:00Z","id":1}}""")), default);
        var e = Assert.Single(seen.Events);
        Assert.True(e.Timestamp >= before.AddSeconds(-1), $"the event got the time {e.Timestamp:o} from its data");
        var big = new JsonObject { ["event"] = "shop:big", ["data"] = new JsonObject { ["body"] = new string('x', 300_000) } };
        Assert.Equal("invalid_event", (await Fails(step(Ctx(big), default))).Code);
        Assert.Single(seen.Events);
    }

    [Fact]
    public async Task ActionPublishEvent_RefusesATypeThatIsNotNamespaceNameWithConfigError_AndPublishesNothing()
    {
        var (_, seen, step) = PublishSetup();
        foreach (var type in new[] { "nocolon", ":x", "a b:c", "" })
            Assert.Equal("config_error", (await Fails(step(Ctx(new JsonObject { ["event"] = type }), default))).Code);
        Assert.Empty(seen.Events);
    }

    // ------------------------------------------------------------------ action.notify

    [Fact]
    public async Task ActionNotify_CreatesTheNotificationWithTheKeyFlowsFlowIdNodeIdAndTheRunInItsData_AndASecondRunUpdatesTheSameKey()
    {
        var n = new FlowsFakeNotifications();
        var step = FlowActionSteps.Notify(() => n);
        var first = Output(await step(Ctx(J("""{"title":"T","message":"M","link":"/x","requiredPermission":"jobs:read","severity":"warning"}""")), default));
        Assert.Equal("flows:flow-1:n", (string?)first["key"]);
        var call = n.Calls[0];
        Assert.Equal("flows:flow-1:n", call.Key);
        Assert.Equal("flows.notify", call.Kind);
        Assert.Equal("warning", call.Severity);
        Assert.Equal("T", call.Title);
        Assert.Equal("M", call.Message);
        Assert.Equal("/x", call.Link);
        Assert.Equal("jobs:read", call.RequiredPermission);
        Assert.True(JsonNode.DeepEquals(J("""{"flowId":"flow-1","flowName":"my-flow","runId":"run-1","nodeId":"n"}"""), call.Data));
        await step(Ctx(J("""{"title":"T2","message":"M2"}"""), runId: "run-2"), default);
        Assert.Single(n.ByKey);
        var updated = n.ByKey["flows:flow-1:n"];
        Assert.Equal("T2", updated.Title);
        Assert.Equal("info", updated.Severity);
        Assert.Equal("run-2", (string?)updated.Data!["runId"]);
        Assert.Null(updated.Link);
    }

    [Fact]
    public async Task ActionNotify_ARefusalOfTheNotificationsServiceIsStepError_WithoutAServiceItIsStepUnavailable()
    {
        var bad = new FlowsFakeNotifications { Refuse = _ => new ArgumentException("title is too long") };
        var refused = await Fails(FlowActionSteps.Notify(() => bad)(Ctx(J("""{"title":"T","message":"M"}""")), default));
        Assert.Equal("step_error", refused.Code);
        Assert.Equal("title is too long", refused.Message);
        Assert.Equal("step_unavailable", (await Fails(FlowActionSteps.Notify(() => null)(Ctx(J("""{"title":"T","message":"M"}""")), default))).Code);
    }

    // ------------------------------------------------------------------ the registry with dependencies

    [Fact]
    public async Task RegisterBuiltInSteps_WithDependencies_AttachesAnExecutorWhereTheDependencyIsThere_AndMarksTheOtherTypesUnavailableWithTheReason()
    {
        var (host, _) = await FlowsStepsHelpers.CommandServerAsync();
        await using var _h = host;
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, deps: new FlowStepDeps { Executor = host.Service<ICliPluginCommandExecutor>() });
        var catalog = registry.Catalog().ToDictionary(e => e.Type);
        Assert.NotNull(registry.Get("action.command")?.Execute);
        Assert.True(catalog["action.command"].Available);
        foreach (var type in new[] { "action.http", "action.publishEvent", "action.notify" })
        {
            Assert.False(catalog[type].Available, type);
            Assert.False(string.IsNullOrEmpty(catalog[type].UnavailableReason), type);
            Assert.False(registry.IsAvailable(type), type);
        }
        Assert.True(catalog["control.set"].Available);
        Assert.Null(catalog["control.set"].UnavailableReason);
    }

    [Fact]
    public void RegisterBuiltInSteps_TheNotifyTypeFollowsTheNotificationsServiceAsItComesAndGoes()
    {
        IQdNotifications? service = null;
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, deps: new FlowStepDeps { Notifications = () => service });
        Assert.False(registry.IsAvailable("action.notify"));
        Assert.Contains("notifications", registry.Catalog().Single(e => e.Type == "action.notify").UnavailableReason);
        service = new FlowsFakeNotifications();
        Assert.True(registry.IsAvailable("action.notify"));
    }

    [Fact]
    public void RegisterBuiltInSteps_ARegistryWithoutDependenciesMadeToValidateDefinitionsKeepsTheActionTypesAsAvailableMetadata()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        Assert.True(registry.IsAvailable("action.http"));
        Assert.Null(registry.Get("action.http")?.Execute);
    }

    [Fact]
    public async Task PublishingAFlowThatUsesAnUnavailableTypeAnswersInvalidDefinition_UnknownType()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, deps: new FlowStepDeps());
        var service = new FlowsService(new FlowsServiceOptions { Store = new InMemoryFlowsStore(), Registry = registry, EventBus = new QdEventBus(), HasPermission = _ => true });
        var definition = J("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"n","type":"action.notify","config":{"title":"T","message":"M"}}],"edges":[{"id":"e1","from":"trigger","to":"n","port":"out"}]}""");
        var flow = await service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "x", Definition = definition });
        var err = await Assert.ThrowsAsync<FlowsException>(() => service.PublishAsync(FlowsService.SystemCaller, flow.Id));
        Assert.Equal("invalid_definition", err.Code);
    }

    [Fact]
    public async Task AddFlows_WiresTheStepsFromTheServicesOfTheServer_SoTheRealServerHasWorkingSteps()
    {
        var (host, ran) = await FlowsStepsHelpers.CommandServerAsync(qd => qd.AddFlows());
        await using var _h = host;
        var catalog = host.Service<FlowStepRegistry>().Catalog().ToDictionary(e => e.Type);
        foreach (var type in new[] { "action.command", "action.http", "action.publishEvent", "action.notify" })
        {
            Assert.True(catalog[type].Available, type);
            Assert.NotNull(host.Service<FlowStepRegistry>().Get(type)!.Execute);
        }
        var service = host.Service<FlowsService>();
        var definition = J("""
            {"schema":1,"permissions":["commands:execute"],"nodes":[
              {"id":"trigger","type":"trigger.manual","config":{}},
              {"id":"say","type":"action.command","config":{"command":"echo wired"}},
              {"id":"tell","type":"action.notify","config":{"title":"Wired","message":"{{ steps.say.output.text }}"}}],
             "edges":[{"id":"e1","from":"trigger","to":"say","port":"out"},{"id":"e2","from":"say","to":"tell","port":"out"}]}
            """);
        var flow = await service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "wired", Definition = definition });
        await service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        var runId = await service.StartRunAsync(flow.Id, null, FlowsService.SystemCaller);
        var run = await service.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(20) });
        Assert.Equal(FlowRunStatuses.Completed, run.Status);
        Assert.Equal(["echo wired"], ran);
        var note = host.Service<IQdNotifications>().Get($"flows:{flow.Id}:tell");
        Assert.Equal("wired", note?.Message);
    }

    private sealed class Dispose(HttpFixture fixture) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(fixture.DisposeAsync());
    }
}
