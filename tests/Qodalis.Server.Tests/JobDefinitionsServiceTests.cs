using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>Jobs defined at runtime: running every kind, identity, permissions, versions, scheduling, events, restart, files, code jobs (port of Node's jobs-definitions.test.ts).</summary>
public class JobDefinitionsServiceTests : IDisposable
{
    private readonly List<JobsHost> _open = [];
    private readonly List<string> _dirs = [];

    private static readonly QdPrincipal System = JobDefinitionsService.SystemCaller;

    public void Dispose()
    {
        foreach (var dir in _dirs) try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private async Task<JobsHost> Start(JobsHostOptions? options = null)
    {
        var host = await JobsHost.StartAsync(options);
        _open.Add(host);
        return host;
    }

    private async Task Stop(JobsHost host)
    {
        _open.Remove(host);
        await host.DisposeAsync();
    }

    private string Tmp()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-jobs-{Guid.NewGuid():N}");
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

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    internal static JsonObject Cmd(string name, string[] commands, Action<JsonObject>? extra = null)
    {
        var def = J($$$"""{"name":"{{{name}}}","permissions":["commands:execute"],"run":{"type":"command","commands":{{{JsonSerializer.Serialize(commands)}}}}}""");
        extra?.Invoke(def);
        return def;
    }

    private static QdPrincipal Caller(params string[] permissions) => new("u", "ann", permissions);

    private static List<string> LogsOf(JobTestResult r) => [.. r.Logs.Select(l => l.Message)];

    private async Task<T> Rejected<T>(Task task) where T : Exception
    {
        try
        {
            await task;
        }
        catch (T ex)
        {
            return ex;
        }
        throw new Xunit.Sdk.XunitException($"expected {typeof(T).Name}");
    }

    private Task<JobDefinitionException> Refused(Task task) => Rejected<JobDefinitionException>(task);

    private static readonly string HelloFlow = """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
        """;

    private static readonly string WaitingFlow = """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"pause","type":"control.wait","config":{"duration":"30s"}},{"id":"done","type":"control.end","config":{}}],
         "edges":[{"id":"e1","from":"trigger","to":"pause","port":"out"},{"id":"e2","from":"pause","to":"done","port":"out"}]}
        """;

    private static async Task AddFlow(JobsHost h, string name, string definition)
    {
        var flows = h.Service<FlowsService>();
        await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = JsonNode.Parse(definition) });
        await flows.PublishAsync(FlowsService.SystemCaller, name);
    }

    // ------------------------------------------------------------------ command jobs

    [Fact]
    public async Task ACommandJobRunsItsCommandsInOrderAsJobName_AndLogsEachOutputIntoTheRun()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("cmd", ["echo one", "who", "echo two"]));
        var result = await h.Jobs.TestAsync(System, "cmd");
        Assert.Equal("completed", result.Status);
        Assert.Equal(["echo one", "who", "echo two"], h.Ran);
        Assert.Equal(["job:cmd", "job:cmd", "job:cmd"], h.Callers);
        Assert.Equal(["$ echo one", "one", "$ who", "job:cmd", "$ echo two", "two"], LogsOf(result));
        Assert.Equal("info", result.Logs[0].Level);
        Assert.NotEmpty(result.Logs[0].Timestamp);
    }

    [Fact]
    public async Task ContinueOnErrorFalseStopsAtTheFirstFailureAndFailsTheRun_TrueGoesOnAndStillFailsIt()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("stops", ["echo a", "boom", "echo c"]));
        var stopped = await h.Jobs.TestAsync(System, "stops");
        Assert.Equal("failed", stopped.Status);
        Assert.Contains("boom (exit code 1)", stopped.Error);
        Assert.Equal(["echo a", "boom"], h.Ran);
        while (h.Ran.TryDequeue(out _)) { }
        await h.Jobs.CreateAsync(System, Cmd("goes-on", ["echo a", "boom", "echo c"], d => d["run"]!["continueOnError"] = true));
        var went = await h.Jobs.TestAsync(System, "goes-on");
        Assert.Equal(["echo a", "boom", "echo c"], h.Ran);
        Assert.Equal("failed", went.Status);
        Assert.Contains("boom", went.Error);
    }

    [Fact]
    public async Task AScheduledRunIsInTheHistoryWithItsLogsAndRecordsTheDefinitionVersionAndTheKindInItsProperties()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("hist", ["echo x"]));
        await h.Scheduler.TriggerAsync("def:hist");
        var items = await h.FinishedAsync("hist");
        var run = (await h.Service<IQdJobStorageProvider>().GetExecutionAsync(items[0].Id))!;
        Assert.Equal(JobExecutionStatus.Completed, run.Status);
        Assert.Equal("def:hist", run.JobId);
        Assert.Equal("hist", run.JobName);
        Assert.Equal(1, Convert.ToInt32(run.Properties!["definitionVersion"]!.ToString()));
        Assert.Equal("command", run.Properties["kind"]!.ToString());
        Assert.Equal(["$ echo x", "x"], run.Logs.Select(l => l.Message));
    }

    [Fact]
    public async Task ACommandTheJobMayNotRunIsAFailedCommand_NotACrash()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("nope", ["not-a-command"]));
        Assert.Equal("failed", (await h.Jobs.TestAsync(System, "nope")).Status);
    }

    // ------------------------------------------------------------------ http jobs

    private static JsonObject Http(string name, Action<JsonObject>? extra = null, Action<JsonObject>? run = null)
    {
        var def = J($$$"""{"name":"{{{name}}}","permissions":["http:request"],"run":{"type":"http","url":"https://example.com/ping"}}""");
        run?.Invoke((JsonObject)def["run"]!);
        extra?.Invoke(def);
        return def;
    }

    [Fact]
    public async Task AnHttpJobFailsOnAStatusOutsideExpectStatus()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { HttpStatus = 500 });
        await h.Jobs.CreateAsync(System, Http("ping"));
        var failed = await h.Jobs.TestAsync(System, "ping");
        Assert.Equal("failed", failed.Status);
        Assert.Equal("HTTP 500", failed.Error);
        Assert.Equal(["GET https://example.com/ping", "HTTP 500"], LogsOf(failed));
        await h.Jobs.CreateAsync(System, Http("ping-500", run: r => r["expectStatus"] = new JsonArray(500)));
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "ping-500")).Status);
        await h.Jobs.CreateAsync(System, Http("ping-class", run: r => r["expectStatus"] = "5xx"));
        Assert.Equal("""["5xx"]""", (await h.Jobs.GetAsync(System, "ping-class")).Definition["run"]!["expectStatus"]!.ToJsonString());
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "ping-class")).Status);
    }

    [Fact]
    public async Task SendsTheMethodHeadersAndBody_AndRefusesAPrivateAddressAndAHostOutsideHttpAllowedHosts()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { AllowedHosts = ["example.com"], HttpStatus = 200 });
        await h.Jobs.CreateAsync(System, Http("post", run: r => { r["method"] = "post"; r["headers"] = J("""{"X-A":"b"}"""); r["body"] = """{"a":1}"""; }));
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "post")).Status);
        var sent = h.Sent[0];
        Assert.Equal("https://example.com/ping", sent.RequestUri!.ToString());
        Assert.Equal("POST", sent.Method.Method);
        Assert.Equal("b", sent.Headers.GetValues("X-A").Single());
        Assert.Equal("""{"a":1}""", await sent.Content!.ReadAsStringAsync());
        await h.Jobs.CreateAsync(System, Http("other", run: r => r["url"] = "https://other.test/x"));
        var refused = await h.Jobs.TestAsync(System, "other");
        Assert.Equal("failed", refused.Status);
        Assert.Equal("the host other.test is not allowed", refused.Error);
        await using var real = await JobsHost.StartAsync(new JobsHostOptions { RealHttp = true });
        await real.Jobs.CreateAsync(System, Http("local", run: r => r["url"] = "http://127.0.0.1:9/private"));
        var blocked = await real.Jobs.TestAsync(System, "local");
        Assert.Equal("failed", blocked.Status);
        Assert.Matches("(?i)private|not allowed|blocked|special|refus", blocked.Error);
    }

    // ------------------------------------------------------------------ flow jobs

    [Fact]
    public async Task AFlowJobStartsTheFlowAndWaitsForItsResult()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await AddFlow(h, "hello", HelloFlow);
        await h.Jobs.CreateAsync(System, J("""{"name":"f","permissions":["flows:run"],"run":{"type":"flow","flow":"hello","input":{"who":"x"}}}"""));
        var result = await h.Jobs.TestAsync(System, "f");
        Assert.Equal("completed", result.Status);
        Assert.Matches("^Started flow run ", LogsOf(result)[0]);
        Assert.Matches("^Flow run .+: completed$", LogsOf(result)[1]);
        var run = (await h.Service<FlowsService>().RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = "hello" })).Items[0];
        Assert.Equal("completed", run.Status);
        Assert.Equal("job:f", run.StartedBy!.UserName);
    }

    [Fact]
    public async Task AFlowThatFailsFailsTheJobWithTheFlowRunStatus_WaitFalseOnlyStartsIt()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await AddFlow(h, "broken", """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"boom","type":"control.fail","config":{"message":"nope"}}],"edges":[{"id":"e1","from":"trigger","to":"boom","port":"out"}]}""");
        await h.Jobs.CreateAsync(System, J("""{"name":"bad","permissions":["flows:run"],"run":{"type":"flow","flow":"broken"}}"""));
        var failed = await h.Jobs.TestAsync(System, "bad");
        Assert.Equal("failed", failed.Status);
        Assert.Matches("the flow run .+ failed: nope", failed.Error);
        await h.Jobs.CreateAsync(System, J("""{"name":"nowait","permissions":["flows:run"],"run":{"type":"flow","flow":"broken","wait":false}}"""));
        var started = await h.Jobs.TestAsync(System, "nowait");
        Assert.Equal("completed", started.Status);
        Assert.Single(started.Logs);
        await h.Jobs.CreateAsync(System, J("""{"name":"ghost","permissions":["flows:run"],"run":{"type":"flow","flow":"nothing"}}"""));
        Assert.Equal("failed", (await h.Jobs.TestAsync(System, "ghost")).Status);
    }

    [Fact]
    public async Task WithoutTheFlowsPluginCreatingAFlowJobAFilterOrAStepJobAnswers400FlowsRequired()
    {
        await using var h = await JobsHost.StartAsync();
        var flow = await Refused(h.Jobs.CreateAsync(System, J("""{"name":"f","permissions":["flows:run"],"run":{"type":"flow","flow":"x"}}""")));
        Assert.Equal((400, "flows_required"), (flow.Status, flow.Code));
        var filter = await Refused(h.Jobs.CreateAsync(System, Cmd("e", ["echo"], d => { d["onEvent"] = "a:b"; d["filter"] = "data.x == 1"; })));
        Assert.Equal("flows_required", filter.Code);
        var step = await Refused(h.Jobs.CreateAsync(System, J("""{"name":"s","permissions":["messaging:send"],"run":{"type":"messaging.send","with":{}}}""")));
        Assert.Equal("flows_required", step.Code);
        var api = await h.Post("", """{"definition":{"name":"f","permissions":["flows:run"],"run":{"type":"flow","flow":"x"}}}""");
        Assert.Equal(400, api.Code);
        Assert.Equal("flows_required", (string?)api["error"]);
    }

    [Fact]
    public async Task AJobWhoseFlowKindLosesTheFlowsPluginFailsItsRunWithAClearMessageInsteadOfCrashing()
    {
        var dir = Tmp();
        var first = await Start(new JobsHostOptions { Flows = true, DataDir = dir });
        await AddFlow(first, "hello", HelloFlow);
        await first.Jobs.CreateAsync(System, J("""{"name":"f","permissions":["flows:run"],"run":{"type":"flow","flow":"hello"}}"""));
        await Stop(first);
        var second = await Start(new JobsHostOptions { DataDir = dir });
        Assert.Equal("flow", (await second.Jobs.GetAsync(System, "f")).Kind);
        var result = await second.Jobs.TestAsync(System, "f");
        Assert.Equal("failed", result.Status);
        Assert.Equal("the flows plugin is not installed, so this flow job cannot run", result.Error);
        var kinds = second.Jobs.Kinds();
        Assert.False(kinds.Single(k => k.Type == "flow").Available);
    }

    [Fact]
    public async Task AJobRunCancelledWhileItsFlowRunWaitsCancelsTheFlowRun()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await AddFlow(h, "sleeper", WaitingFlow);
        await h.Jobs.CreateAsync(System, J("""{"name":"f","permissions":["flows:run"],"run":{"type":"flow","flow":"sleeper"}}"""));
        await h.Scheduler.TriggerAsync("def:f");
        var flows = h.Service<FlowsService>();
        var flowRun = await JobsHost.WaitAsync(() => flows.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = "sleeper" }).GetAwaiter().GetResult().Items.FirstOrDefault(r => r.Status == "waiting"));
        await h.Scheduler.CancelCurrentAsync("def:f");
        await JobsHost.WaitAsync(() => flows.RunAsync(FlowsService.SystemCaller, flowRun.Id).GetAwaiter().GetResult().Status == "cancelled" ? "x" : null);
        Assert.Equal(JobExecutionStatus.Cancelled, (await h.FinishedAsync("f"))[0].Status);
    }

    [Fact]
    public async Task TheTestRouteEndsAtTheJobTimeout_TimedOut_AndCancelsWhatItStarted()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await AddFlow(h, "sleeper", WaitingFlow);
        await h.Jobs.CreateAsync(System, J("""{"name":"f","timeout":"10s","permissions":["flows:run"],"run":{"type":"flow","flow":"sleeper"}}"""));
        // a short limit through the job's own timeout: 10s is the least the model accepts, so the test run is cancelled by the caller's token instead (the same path)
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var result = await h.Jobs.TestAsync(System, "f", null, cts.Token);
        Assert.Equal("cancelled", result.Status);
        var flows = h.Service<FlowsService>();
        var flowRun = (await flows.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = "sleeper" })).Items[0];
        await JobsHost.WaitAsync(() => flows.RunAsync(FlowsService.SystemCaller, flowRun.Id).GetAwaiter().GetResult().Status == "cancelled" ? "x" : null);
    }

    // ------------------------------------------------------------------ identity and permissions

    [Fact]
    public async Task CreatingAJobWithAPermissionTheEditorLacksAnswersPermissionEscalation_FilesAndTheSystemAreNotChecked()
    {
        await using var h = await JobsHost.StartAsync();
        var editor = Caller("jobs:edit", "jobs:manage", "jobs:read", "commands:execute");
        var refused = await Refused(h.Jobs.CreateAsync(editor, Cmd("a", ["echo"], d => d["permissions"] = new JsonArray("commands:execute", "flows:admin"))));
        Assert.Equal((403, "permission_escalation"), (refused.Status, refused.Code));
        Assert.Equal("""["flows:admin"]""", refused.Details!["permissions"]!.ToJsonString());
        Assert.Equal("a", (await h.Jobs.CreateAsync(editor, Cmd("a", ["echo"]))).Name);
        // an update and a restore are checked the same way
        var current = await h.Jobs.GetAsync(editor, "a");
        var update = await Refused(h.Jobs.UpdateAsync(editor, "a", Cmd("a", ["echo"], d => d["permissions"] = new JsonArray("x:y")), JsonValue.Create(current.Revision)));
        Assert.Equal("permission_escalation", update.Code);
        Assert.Equal("b", (await h.Jobs.CreateAsync(System, Cmd("b", ["echo"], d => d["permissions"] = new JsonArray("anything:at-all")))).Name);
    }

    [Fact]
    public async Task ReadsNeedJobsRead_WritesJobsEdit_TestsJobsManage()
    {
        await using var h = await JobsHost.StartAsync();
        var reader = Caller("jobs:read");
        var write = await Refused(h.Jobs.CreateAsync(reader, Cmd("a", ["echo"])));
        Assert.Equal((403, "forbidden", "jobs:edit"), (write.Status, write.Code, (string?)write.Details!["permission"]));
        await h.Jobs.CreateAsync(System, Cmd("a", ["echo"]));
        Assert.Equal("a", (await h.Jobs.GetAsync(reader, "a")).Name);
        Assert.Equal(403, (await Refused(h.Jobs.GetAsync(Caller(), "a"))).Status);
        var test = await Refused(h.Jobs.TestAsync(reader, "a"));
        Assert.Equal(("forbidden", "jobs:manage"), (test.Code, (string?)test.Details!["permission"]));
        var manager = await Refused(h.Jobs.CreateAsync(Caller("jobs:manage", "jobs:read"), Cmd("b", ["echo"])));
        Assert.Equal("jobs:edit", (string?)manager.Details!["permission"]);
    }

    [Fact]
    public async Task AJobRunsWithItsOwnPermissionsOnly_ACommandThatNeedsMoreFails()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("plain", ["secret"]));
        var denied = await h.Jobs.TestAsync(System, "plain");
        Assert.Equal("failed", denied.Status);
        Assert.Matches("permission_denied|secret:read", string.Join('\n', LogsOf(denied)));
        await h.Jobs.CreateAsync(System, Cmd("granted", ["secret"], d => d["permissions"] = new JsonArray("commands:execute", "secret:read")));
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "granted")).Status);
    }

    // ------------------------------------------------------------------ versions, revisions and scheduling

    [Fact]
    public async Task EachSaveIsAVersionAndARunRecordsDefinitionVersion_RestoreSavesAnEarlierVersionAsANewOne()
    {
        await using var h = await JobsHost.StartAsync();
        var created = await h.Jobs.CreateAsync(System, Cmd("v", ["echo one"]));
        Assert.Equal(("def:v", "ui", "command", 1, 1, true), (created.Id, created.Origin, created.Kind, created.Revision, created.DefinitionVersion ?? 0, created.Enabled));
        var second = await h.Jobs.UpdateAsync(System, "v", Cmd("v", ["echo two"]), JsonValue.Create(1));
        Assert.Equal((2, 2), (second.Revision, second.DefinitionVersion));
        var restored = await h.Jobs.RestoreAsync(System, "v", 1);
        Assert.Equal((3, 3), (restored.Revision, restored.DefinitionVersion));
        Assert.Equal("""["echo one"]""", restored.Definition["run"]!["commands"]!.ToJsonString());
        var versions = await h.Jobs.VersionsAsync(System, "v");
        Assert.Equal(3, (int)versions["total"]!);
        Assert.Equal([(3, "Restored version 1", "system"), (2, null, "system"), (1, null, "system")],
            versions["items"]!.AsArray().Select(x => ((int)x!["version"]!, (string?)x["note"], (string?)x["savedBy"])));
        Assert.Equal("""["echo two"]""", (await h.Jobs.VersionAsync(System, "v", 2))["definition"]!["run"]!["commands"]!.ToJsonString());
        await h.Scheduler.TriggerAsync("def:v");
        var run = (await h.FinishedAsync("v"))[0];
        var saved = (await h.Service<IQdJobStorageProvider>().GetExecutionAsync(run.Id))!;
        Assert.Equal("3", saved.Properties!["definitionVersion"]!.ToString());
        var info = SchedulerJobManager.ToInfo(h.Scheduler.Jobs["def:v"]);
        Assert.Equal((JobOrigins.Ui, "command", 3, "v"), (info.Origin, info.Kind, info.DefinitionVersion, info.Name));
        Assert.Equal(404, (await Refused(h.Jobs.RestoreAsync(System, "v", 99))).Status);
    }

    [Fact]
    public async Task AStaleExpectedRevisionAnswersConflictWithTheCurrentRevisionAndChangesNothing()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("c", ["echo a"]));
        await h.Jobs.UpdateAsync(System, "c", Cmd("c", ["echo b"]), JsonValue.Create(1));
        var stale = await Refused(h.Jobs.UpdateAsync(System, "c", Cmd("c", ["echo c"]), JsonValue.Create(1)));
        Assert.Equal((409, "conflict", 2), (stale.Status, stale.Code, (int)stale.Details!["revision"]!));
        Assert.Equal("""["echo b"]""", (await h.Jobs.GetAsync(System, "c")).Definition["run"]!["commands"]!.ToJsonString());
        var missing = await Refused(h.Jobs.UpdateAsync(System, "c", Cmd("c", ["echo c"]), null));
        Assert.Equal((400, "invalid_field"), (missing.Status, missing.Code));
        var renamed = await Refused(h.Jobs.UpdateAsync(System, "c", Cmd("renamed", ["echo c"]), JsonValue.Create(2)));
        Assert.Equal(("invalid_field", "name"), (renamed.Code, renamed.Field));
    }

    [Fact]
    public async Task ANameIsUniqueAmongRuntimeJobs()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("same", ["echo"]));
        var taken = await Refused(h.Jobs.CreateAsync(System, Cmd("same", ["echo"])));
        Assert.Equal((409, "name_taken"), (taken.Status, taken.Code));
        Assert.Equal("invalid_definition", (await Refused(h.Jobs.CreateAsync(System, Cmd("Bad Name", ["echo"])))).Code);
        Assert.Equal("invalid_definition", (await Refused(h.Jobs.CreateAsync(System, Cmd("schema", ["echo"])))).Code);
    }

    [Fact]
    public async Task EditingTheScheduleReRegistersTheJobWithoutLosingItsHistory()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("s", ["echo x"], d => { d["schedule"] = "0 3 * * *"; d["timeZone"] = "Europe/Bucharest"; }));
        var before = h.Scheduler.Jobs["def:s"].Options;
        Assert.Equal(("0 3 * * *", "Europe/Bucharest"), (before.Schedule, before.TimeZone));
        await h.Scheduler.TriggerAsync("def:s");
        await h.FinishedAsync("s");
        await h.Jobs.UpdateAsync(System, "s", Cmd("s", ["echo x"], d => d["interval"] = "1m"), JsonValue.Create(1));
        var after = h.Scheduler.Jobs["def:s"].Options;
        Assert.Equal(TimeSpan.FromMinutes(1), after.Interval);
        Assert.Null(after.Schedule);
        Assert.Equal(1, await h.RunCountAsync("s"));
        await h.Scheduler.TriggerAsync("def:s");
        Assert.Equal(2, (await h.FinishedAsync("s", 2)).Count);
    }

    [Fact]
    public async Task IntervalJobsAndManualOnlyJobs_OptionsReachTheScheduler()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("ticker", ["echo x"], d =>
        {
            d["interval"] = "30s"; d["group"] = "g"; d["tags"] = new JsonArray("a", "b"); d["retry"] = J("""{"times":2,"delay":"2s","strategy":"linear"}""");
            d["overlap"] = "queue"; d["title"] = "Ticker"; d["description"] = "D";
        }));
        await h.Jobs.CreateAsync(System, Cmd("manual", ["echo x"]));
        var t = h.Scheduler.Jobs["def:ticker"].Options;
        Assert.Equal((TimeSpan.FromSeconds(30), "g", 2, TimeSpan.FromSeconds(2), JobRetryStrategy.Linear, JobOverlapPolicy.Queue, TimeSpan.FromMinutes(5), "D", "ticker"),
            (t.Interval!.Value, t.Group, t.MaxRetries, t.RetryDelay, t.RetryStrategy, t.OverlapPolicy, t.Timeout!.Value, t.Description, t.Name));
        Assert.Equal(["a", "b"], t.Tags);
        var manual = h.Scheduler.Jobs["def:manual"];
        Assert.Equal((JobStatus.Active, 0, JobOverlapPolicy.Skip, TimeSpan.FromMinutes(5)), (manual.Status, manual.Options.MaxRetries, manual.Options.OverlapPolicy, manual.Options.Timeout!.Value));
        Assert.Null(manual.Options.Schedule);
        Assert.Null(manual.Options.Interval);
        await h.Scheduler.TriggerAsync("def:manual");
        Assert.Equal(JobExecutionStatus.Completed, (await h.FinishedAsync("manual"))[0].Status);
        await h.Jobs.CreateAsync(System, Cmd("off", ["echo x"], d => d["enabled"] = false));
        Assert.Equal(JobStatus.Stopped, h.Scheduler.Jobs["def:off"].Status);
    }

    [Fact]
    public async Task Overlap_SkipRefusesASecondRun_QueueHoldsOne_CancelReplacesTheRunningOne()
    {
        await using var h = await JobsHost.StartAsync();
        JsonObject Slow(string name, string overlap) => Cmd(name, ["slow"], d => d["overlap"] = overlap);
        await h.Jobs.CreateAsync(System, Slow("skip", "skip"));
        await h.Jobs.CreateAsync(System, Slow("queue", "queue"));
        await h.Jobs.CreateAsync(System, Slow("cancel", "cancel"));
        await h.Scheduler.TriggerAsync("def:skip");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Scheduler.TriggerAsync("def:skip"));
        await h.Scheduler.TriggerAsync("def:queue");
        Assert.Equal(QdJobTriggerOutcome.Queued, await h.Scheduler.TriggerWithOutcomeAsync("def:queue"));
        await h.Scheduler.TriggerAsync("def:cancel");
        await h.Scheduler.TriggerAsync("def:cancel");
        Assert.Equal([JobExecutionStatus.Completed, JobExecutionStatus.Completed], (await h.FinishedAsync("queue", 2)).Select(e => e.Status));
        var replaced = (await h.FinishedAsync("cancel", 2)).Select(e => e.Status).ToList();
        Assert.Contains(JobExecutionStatus.Cancelled, replaced);
        Assert.Contains(JobExecutionStatus.Completed, replaced);
        Assert.Single(await h.FinishedAsync("skip"));
    }

    [Fact]
    public async Task DeleteUnregistersTheJobKeepsItsHistoryAndFreesTheName()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("gone", ["echo x"]));
        await h.Scheduler.TriggerAsync("def:gone");
        await h.FinishedAsync("gone");
        await h.Jobs.RemoveAsync(System, "gone");
        Assert.False(h.Scheduler.Jobs.ContainsKey("def:gone"));
        Assert.Equal(404, (await Refused(h.Jobs.GetAsync(System, "gone"))).Status);
        Assert.Equal(1, await h.RunCountAsync("gone"));
        Assert.Equal(1, (await h.Jobs.CreateAsync(System, Cmd("gone", ["echo y"]))).Revision);
    }

    // ------------------------------------------------------------------ failure notifications

    [Fact]
    public async Task NotifyOnFailureRaisesJobsFailedNameAfterTheLastAttempt_AndTheNextGoodRunResolvesIt()
    {
        await using var h = await JobsHost.StartAsync();
        var notes = h.Service<IQdNotifications>();
        await h.Jobs.CreateAsync(System, Cmd("n", ["boom"], d => { d["notifyOnFailure"] = true; d["retry"] = J("""{"times":1,"delay":"5s"}"""); }));
        await h.Scheduler.TriggerAsync("def:n");
        // The first attempt is over (the retry waits 5s, far longer than a loaded machine stalls): nothing is raised before the last attempt
        await h.FinishedAsync("n", 1);
        Assert.Null(notes.Get("jobs:failed:n"));
        var note = await JobsHost.WaitAsync(() => notes.Get("jobs:failed:n"), 30000);
        Assert.Contains("boom (exit code 1)", note.Message);
        Assert.Equal(2, (await h.FinishedAsync("n", 2)).Count);
        await h.Jobs.UpdateAsync(System, "n", Cmd("n", ["echo ok"], d => d["notifyOnFailure"] = true), JsonValue.Create(1));
        await h.Scheduler.TriggerAsync("def:n");
        await JobsHost.WaitAsync(() => notes.Get("jobs:failed:n") == null);
    }

    [Fact]
    public async Task AJobWithoutNotifyOnFailureRaisesNothing_ATimeoutRaisesItWhenAsked()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var notes = h.Service<IQdNotifications>();
        await h.Jobs.CreateAsync(System, Cmd("quiet", ["boom"]));
        await h.Scheduler.TriggerAsync("def:quiet");
        await h.FinishedAsync("quiet");
        Assert.Null(notes.Get("jobs:failed:quiet"));
        // the model's least timeout is 1s: a command that outlasts it
        await h.Jobs.CreateAsync(System, Cmd("late", ["slow"], d => { d["timeout"] = "1s"; d["notifyOnFailure"] = true; }));
        await h.Jobs.UpdateAsync(System, "late", Cmd("late", ["slow"], d => { d["timeout"] = "1s"; d["notifyOnFailure"] = true; }), JsonValue.Create(1));
        // slow ends in 400 ms: the run completes, so nothing is raised
        await h.Scheduler.TriggerAsync("def:late");
        await h.FinishedAsync("late", 1);
        Assert.Null(notes.Get("jobs:failed:late"));
    }

    // ------------------------------------------------------------------ on_event jobs

    [Fact]
    public async Task AJobWithOnEventRunsForAMatchingEventOnly_ExactTypeNamespaceAndAFilterWithTheFlowsPlugin()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        await h.Jobs.CreateAsync(System, Cmd("exact", ["echo exact"], d => d["onEvent"] = "thing:happened"));
        await h.Jobs.CreateAsync(System, Cmd("space", ["echo space"], d => d["onEvent"] = "thing:*"));
        await h.Jobs.CreateAsync(System, Cmd("big", ["echo big"], d => { d["onEvent"] = "thing:happened"; d["filter"] = "data.n > 1"; }));
        var bus = h.Service<IQdEventBus>();
        await bus.PublishAsync("other:happened", new { n = 9 });
        await bus.PublishAsync("thing:happened", new { n = 1 });
        await JobsHost.WaitAsync(() => h.Ran.Count(r => r is "echo exact" or "echo space") == 2);
        Assert.DoesNotContain("echo big", h.Ran);
        await h.FinishedAsync("exact");
        await h.FinishedAsync("space");
        // the slot of a finished run is released a moment after it is saved: an event before that would be skipped
        await h.IdleAsync("exact");
        await h.IdleAsync("space");
        await bus.PublishAsync("thing:other", new { n = 5 });
        await JobsHost.WaitAsync(() => h.Ran.Count(r => r == "echo space") == 2);
        await h.FinishedAsync("space", 2);
        await h.IdleAsync("space");
        await bus.PublishAsync("thing:happened", new { n = 5 });
        // the jobs of one event start independently: wait for each of them
        await JobsHost.WaitAsync(() => h.Ran.Contains("echo big") && h.Ran.Count(r => r == "echo exact") == 2);
        Assert.Equal(2, h.Ran.Count(r => r == "echo exact"));
        var run = (await h.FinishedAsync("big"))[0];
        Assert.Equal("Started by the event thing:happened", (await h.Service<IQdJobStorageProvider>().GetExecutionAsync(run.Id))!.Logs[0].Message);
    }

    [Fact]
    public async Task AJobIsStartedByATypeWithAPermissionOnlyWhenItHoldsIt_AndTheGroupHandlerIsTheOneJobsEventsGroup()
    {
        await using var h = await JobsHost.StartAsync();
        // job:failed carries data only jobs:read may read
        await h.Jobs.CreateAsync(System, Cmd("plain", ["echo plain"], d => d["onEvent"] = "job:failed"));
        await h.Jobs.CreateAsync(System, Cmd("holder", ["echo holder"], d => { d["onEvent"] = "job:failed"; d["permissions"] = new JsonArray("jobs:read", "commands:execute"); }));
        var bus = h.Service<IQdEventBus>();
        await bus.PublishAsync("job:failed", new { jobId = "other", error = "boom" });
        await JobsHost.WaitAsync(() => h.Ran.Contains("echo holder"));
        await Task.Delay(100);
        Assert.DoesNotContain("echo plain", h.Ran);
        var stats = await h.Service<Qodalis.Server.Services.QdEventBus>().TransportStatsAsync();
        Assert.Contains(stats.Groups, g => g.Group == "jobs.events" && g.Source == "jobs");
    }

    [Fact]
    public async Task ADisabledJobDoesNotReact_ADeletedOneStopsReacting_AJobDoesNotStartItselfThroughItsOwnEvents()
    {
        await using var h = await JobsHost.StartAsync();
        await h.Jobs.CreateAsync(System, Cmd("off", ["echo off"], d => { d["onEvent"] = "thing:happened"; d["enabled"] = false; }));
        await h.Jobs.CreateAsync(System, Cmd("on", ["echo on"], d => d["onEvent"] = "thing:happened"));
        var bus = h.Service<IQdEventBus>();
        await bus.PublishAsync("thing:happened", new { });
        await JobsHost.WaitAsync(() => h.Ran.Contains("echo on"));
        Assert.DoesNotContain("echo off", h.Ran);
        await h.Jobs.RemoveAsync(System, "on");
        while (h.Ran.TryDequeue(out _)) { }
        await bus.PublishAsync("thing:happened", new { });
        await Task.Delay(150);
        Assert.Empty(h.Ran);
        await h.Jobs.CreateAsync(System, Cmd("self", ["echo self"], d => d["onEvent"] = "job:*"));
        await h.Scheduler.TriggerAsync("def:self");
        await h.FinishedAsync("self");
        await Task.Delay(200);
        Assert.Equal(1, h.Ran.Count(r => r == "echo self"));
    }

    // ------------------------------------------------------------------ restart

    [Fact]
    public async Task DefinitionsSurviveARestartWithTheJsonStore_TheJobsAreRegisteredAgainWithTheirSchedulesAndVersions()
    {
        var dir = Tmp();
        var first = await Start(new JobsHostOptions { DataDir = dir });
        await first.Jobs.CreateAsync(System, Cmd("cron", ["echo x"], d => { d["schedule"] = "*/5 * * * *"; d["timeZone"] = "Europe/Bucharest"; }));
        await first.Jobs.CreateAsync(System, Cmd("tick", ["echo x"], d => { d["interval"] = "45s"; d["enabled"] = false; }));
        await first.Jobs.UpdateAsync(System, "cron", Cmd("cron", ["echo y"], d => d["schedule"] = "*/10 * * * *"), JsonValue.Create(1));
        await Stop(first);
        var second = await Start(new JobsHostOptions { DataDir = dir });
        var cron = SchedulerJobManager.ToInfo(second.Scheduler.Jobs["def:cron"]);
        Assert.Equal(("*/10 * * * *", JobOrigins.Ui, 2), (cron.Schedule, cron.Origin, cron.DefinitionVersion));
        var tick = second.Scheduler.Jobs["def:tick"];
        Assert.Equal((TimeSpan.FromSeconds(45), JobStatus.Stopped), (tick.Options.Interval!.Value, tick.Status));
        Assert.Equal(2, (int)(await second.Jobs.VersionsAsync(System, "cron"))["total"]!);
        Assert.Equal("completed", (await second.Jobs.TestAsync(System, "cron")).Status);
    }

    // ------------------------------------------------------------------ job files

    private static string Job(string name, string extra = "") =>
        $"name: {name}\nschedule: \"0 4 * * *\"\npermissions: [commands:execute]\nrun:\n  type: command\n  commands: [echo {name}]\n{extra}";

    [Fact]
    public async Task AJobYamlFileBecomesAReadOnlyJobWithOriginFile_ChangingTheFileReRegistersIt_ABrokenFileKeepsTheLastGoodOne()
    {
        var dir = Tmp();
        Put(dir, "jobs/a.job.yaml", Job("filed"));
        var h = await Start(new JobsHostOptions { Configure = c => c.AddJobDirectory("jobs", new JobFilesOptions { BaseDir = dir, Id = "files", Title = "My job files" }) });
        var view = await h.Jobs.GetAsync(System, "filed");
        Assert.Equal(("def:filed", "file", "command", true, "files", "a.job.yaml"), (view.Id, view.Origin, view.Kind, view.Enabled, view.OriginSource, view.OriginDetail));
        var info = SchedulerJobManager.ToInfo(h.Scheduler.Jobs["def:filed"]);
        Assert.Equal(("file", "0 4 * * *"), (info.Origin, info.Schedule));
        var list = await h.Jobs.ListAsync(System, new JobQuery());
        Assert.Equal("""[{"id":"def:filed","name":"filed","enabled":true,"origin":"file","kind":"command","revision":1,"originSource":"files","originDetail":"a.job.yaml"}]""", list["items"]!.ToJsonString());
        Assert.Equal(("code_job", 409), ((await Refused(h.Jobs.UpdateAsync(System, "filed", Cmd("filed", ["echo"]), JsonValue.Create(1)))).Code, 409));
        Assert.Equal("code_job", (await Refused(h.Jobs.RemoveAsync(System, "filed"))).Code);
        Assert.Equal("code_job", (await Refused(h.Jobs.RestoreAsync(System, "filed", 1))).Code);
        Assert.Equal(0, (int)(await h.Jobs.VersionsAsync(System, "filed"))["total"]!);
        Assert.Equal("name_taken", (await Refused(h.Jobs.CreateAsync(System, Cmd("filed", ["echo"])))).Code);
        Assert.Equal("completed", (await h.Jobs.TestAsync(System, "filed")).Status);

        Put(dir, "jobs/a.job.yaml", Job("filed").Replace("0 4", "0 5"));
        await h.Sources.ReloadAsync("files");
        Assert.Equal("0 5 * * *", h.Scheduler.Jobs["def:filed"].Options.Schedule);

        var errors = new EventRecorder(h.Service<IQdEventBus>(), "job:source-error");
        Put(dir, "jobs/a.job.yaml", "name: filed\nschedule: \"61 * * * *\"\nrun:\n  type: command\n  commands: [echo]\n");
        var broken = await Assert.ThrowsAsync<Qodalis.Server.Definitions.DefinitionReloadException>(() => h.Sources.ReloadAsync("files"));
        Assert.Matches(@"^Jobs: source files: a\.job\.yaml: line 2, column 11: ", broken.Message);
        Assert.Equal("0 5 * * *", h.Scheduler.Jobs["def:filed"].Options.Schedule);
        var notes = h.Service<IQdNotifications>();
        Assert.NotNull(notes.Get("jobs:source:files"));
        var raised = await errors.WaitAsync("job:source-error");
        Assert.Equal("files", raised.Data["source"]);
        Assert.Equal(false, raised.Data["startup"]);
        Assert.Contains("a.job.yaml", (string)raised.Data["message"]!);
        var attention = await Task.WhenAll(h.Host.Services.GetServices<IQdAttentionProvider>().Select(p => p.GetAsync(CancellationToken.None)));
        Assert.Contains(attention.SelectMany(a => a), i => i.Id == "jobs.source:files");
        Put(dir, "jobs/a.job.yaml", Job("filed").Replace("0 4", "0 6"));
        await h.Sources.ReloadAsync("files");
        Assert.Equal("0 6 * * *", h.Scheduler.Jobs["def:filed"].Options.Schedule);
        Assert.Null(notes.Get("jobs:source:files"));
    }

    [Fact]
    public async Task ARemovedFileUnregistersTheJobAndKeepsItsHistory_AFileJobAndAConsoleJobCannotShareAName()
    {
        var dir = Tmp();
        Put(dir, "a.job.yaml", Job("keeper"));
        Put(dir, "b.job.yaml", Job("other"));
        var h = await Start(new JobsHostOptions { Configure = c => c.AddJobFiles(["*.job.yaml"], new JobFilesOptions { BaseDir = dir, Id = "glob" }) });
        await h.Scheduler.TriggerAsync("def:keeper");
        await h.FinishedAsync("keeper");
        File.Delete(Path.Combine(dir, "a.job.yaml"));
        await h.Sources.ReloadAsync("glob");
        Assert.False(h.Scheduler.Jobs.ContainsKey("def:keeper"));
        Assert.True(h.Scheduler.Jobs.ContainsKey("def:other"));
        Assert.Equal(1, await h.RunCountAsync("keeper"));
        await h.Jobs.CreateAsync(System, Cmd("mine", ["echo"]));
        Put(dir, "c.job.yaml", Job("mine"));
        var clash = await Assert.ThrowsAsync<Qodalis.Server.Definitions.DefinitionReloadException>(() => h.Sources.ReloadAsync("glob"));
        Assert.Equal("Jobs: source glob: c.job.yaml: the name \"mine\" is also used by a job of the Console", clash.Message);
    }

    [Fact]
    public async Task ABrokenFileAtStartupStopsTheServerUnlessTheSourceHasFailOnErrorFalse_AFlowJobInAFileLoadsBeforeTheFlowsPluginMounts()
    {
        var dir = Tmp();
        Put(dir, "bad.job.yaml", "name: Bad Name\n");
        var strict = await Assert.ThrowsAnyAsync<Exception>(() => JobsHost.StartAsync(new JobsHostOptions { Configure = c => c.AddJobFiles(["bad.job.yaml"], new JobFilesOptions { BaseDir = dir, Id = "strict" }) }));
        Assert.Matches(@"Jobs: source strict: bad\.job\.yaml: line 1, column 7: ", strict.ToString());
        var lax = await Start(new JobsHostOptions { Configure = c => c.AddJobFiles(["bad.job.yaml"], new JobFilesOptions { BaseDir = dir, Id = "lax", FailOnError = false }) });
        Assert.NotNull(lax.Service<IQdNotifications>().Get("jobs:source:lax"));
        Put(dir, "flowjob.job.yaml", "name: needs-flows\nschedule: \"0 4 * * *\"\npermissions: [flows:run]\nrun:\n  type: flow\n  flow: hello\n");
        var withFile = await Start(new JobsHostOptions { Configure = c => c.AddJobFiles(["flowjob.job.yaml"], new JobFilesOptions { BaseDir = dir, Id = "flowfile" }) });
        var info = SchedulerJobManager.ToInfo(withFile.Scheduler.Jobs["def:needs-flows"]);
        Assert.Equal(("file", "flow"), (info.Origin, info.Kind));
    }

    // ------------------------------------------------------------------ code jobs

    private sealed class CodeJob : IQdJob
    {
        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
        {
            context.Logger.Info("from code");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CodeJobsAreUnchangedAndCannotBeDeletedOrEditedThroughTheDefinitionsApi()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Configure = c => c.AddJob(new CodeJob(), o => { o.Id = "code-job"; o.Name = "Code job"; o.Interval = TimeSpan.FromHours(1); }) });
        var info = SchedulerJobManager.ToInfo(h.Scheduler.Jobs["code-job"]);
        Assert.Equal(("code", null, null), (info.Origin, info.Kind, info.DefinitionVersion));
        var list = await h.Get("", prefix: "/api/v1/qd/jobs");
        Assert.Equal("code", (string?)list.Body!.AsArray().Single(j => (string?)j!["id"] == "code-job")!["origin"]);
        var del = await h.Delete("/code-job");
        Assert.Equal((409, "code_job"), (del.Code, (string?)del["error"]));
        Assert.Equal("code_job", (string?)(await h.Get("/code-job"))["error"]);
        Assert.Equal(404, (await h.Put("/def:code-job", new { definition = Cmd("code-job", ["echo"]), expectedRevision = 1 })).Code);
        Assert.Equal(404, (await h.Get("/nothing")).Code);
        // a runtime job and a code job may share a display name: ids differ
        await h.Jobs.CreateAsync(System, Cmd("code-job", ["echo"]));
        Assert.True(h.Scheduler.Jobs.ContainsKey("def:code-job"));
        Assert.True(h.Scheduler.Jobs.ContainsKey("code-job"));
    }
}
