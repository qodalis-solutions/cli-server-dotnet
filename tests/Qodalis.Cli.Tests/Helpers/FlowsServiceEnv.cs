using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Actions;
using Qodalis.Cli.Abstractions.Commands;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Services;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>The commands of the service level environment: <c>echo &lt;text&gt;</c> answers the text (the vectors' only command).</summary>
public sealed class EchoExecutor : ICliPluginCommandExecutor
{
    public List<string> Ran { get; } = [];

    public IReadOnlyList<string> RequiredPermissions(string rawCommand) => ["commands:execute"];

    public string Text(CliServerResponse response) => string.Concat(response.Outputs.OfType<TextOutput>().Select(o => o.Value));

    public Task<CliServerResponse> ExecuteAsync(string rawCommand, CliPrincipal caller, CancellationToken cancellationToken = default)
    {
        lock (Ran) Ran.Add(rawCommand);
        var missing = CliPermissionMatcher.Missing(caller.Permissions, ["commands:execute"]);
        if (missing.Count > 0) return Task.FromResult(new CliServerResponse { ExitCode = 1, Outputs = [new TextOutput { Value = $"permission_denied: {string.Join(",", missing)}" }] });
        var parts = rawCommand.Trim().Split(' ', 2);
        if (parts[0] != "echo") return Task.FromResult(new CliServerResponse { ExitCode = 1, Outputs = [new TextOutput { Value = $"unknown command {parts[0]}" }] });
        // echo prints its words as a shell would: quotes removed, one space between words
        return Task.FromResult(new CliServerResponse { ExitCode = 0, Outputs = [new TextOutput { Value = parts.Length > 1 ? string.Join(' ', SplitWords(parts[1])) : "" }] });
    }

    /// <summary>Splits text into words like a shell: whitespace separates, quotes are removed, a backslash escapes outside quotes, and <c>\"</c> and <c>\\</c> inside double quotes.</summary>
    public static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\\' && i + 1 < text.Length)
            {
                current.Append(text[++i]);
                inWord = true;
                continue;
            }
            var end = -1;
            if (ch is '"' or '\'')
                for (var j = i + 1; j < text.Length; j++)
                {
                    if (ch == '"' && text[j] == '\\' && j + 1 < text.Length && text[j + 1] is '"' or '\\') j++;
                    else if (text[j] == ch) { end = j; break; }
                }
            if (end != -1)
            {
                var inner = text.Substring(i + 1, end - i - 1);
                current.Append(ch == '"' ? System.Text.RegularExpressions.Regex.Replace(inner, @"\\([""\\])", "$1") : inner);
                inWord = true;
                i = end;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (inWord) words.Add(current.ToString());
                current.Clear();
                inWord = false;
            }
            else
            {
                current.Append(ch);
                inWord = true;
            }
        }
        if (inWord) words.Add(current.ToString());
        return words;
    }
}

/// <summary>A request the HTTP stub got.</summary>
public sealed record StubRequest(string Method, string Url, Dictionary<string, string> Headers);

/// <summary>Answers <c>http://stub.test/&lt;path&gt;</c> from a table by path ({ status?, headers?, body? }; a body that is not text is sent as JSON; an unknown path answers 404).</summary>
public sealed class HttpStub(JsonObject? table) : HttpMessageHandler
{
    public List<StubRequest> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        foreach (var (name, values) in request.Headers) headers[name] = string.Join(", ", values);
        if (request.Content != null) foreach (var (name, values) in request.Content.Headers) headers[name] = string.Join(", ", values);
        lock (Requests) Requests.Add(new StubRequest(request.Method.Method, request.RequestUri!.ToString(), headers));
        var answer = table?[request.RequestUri!.AbsolutePath] as JsonObject;
        var status = answer?["status"] is { } s ? (int)s.GetValue<double>() : answer == null ? 404 : 200;
        var body = answer == null ? JsonValue.Create("not found") : answer["body"];
        var isText = body is JsonValue v && v.TryGetValue<string>(out _);
        var text = body == null ? "null" : isText ? body.GetValue<string>() : body.ToJsonString();
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, isText ? "text/plain" : "application/json") };
        if (answer?["headers"] is JsonObject extra) foreach (var (name, value) in extra) response.Headers.TryAddWithoutValidation(name, value?.GetValue<string>());
        return Task.FromResult(response);
    }
}

/// <summary>What a case of the second engine vectors sets up (the members of the file that the environment reads).</summary>
public sealed class FlowsServiceEnvOptions
{
    public DateTimeOffset Start { get; init; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
    public int MaxRunSeconds { get; init; } = 86_400;

    /// <summary>The settings of the case: <c>maxRunSeconds</c>, <c>maxRunDays</c> and <c>maxRunSteps</c>.</summary>
    public JsonObject? Settings { get; init; }

    public JsonObject? Http { get; init; }

    /// <summary>Where the engine and the service log (tests that read the server log).</summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; init; }

    public Dictionary<string, string>? Secrets { get; init; }

    /// <summary>User to the groups they belong to (the directory of people for tasks).</summary>
    public Dictionary<string, List<string>>? People { get; init; }
}

/// <summary>
/// The SERVICE level environment of the shared engine vectors (<c>flows-engine-vectors-2.json</c>), built to be reused by every part of the port: the real service,
/// engine, worker and custom actions on the memory store, a clock only <see cref="Advance"/> moves, the command <c>echo</c>, the step <c>demo.park</c>, an HTTP stub
/// at <c>http://stub.test</c>, secrets and a directory of people. The worker is not hosted: <see cref="SettleAsync"/> ticks it while it waits, until every run is
/// finished or waiting for something that is not due, and never moves the clock further than the small timers of the engine (a poll of 100 ms).
/// The primitives of the parts not ported yet are hooks (<see cref="Signal"/>, <see cref="CompleteTask"/>, <see cref="CancelTask"/>, <see cref="Tasks"/>): set by
/// the part that adds them, and until then they say which part is pending.
/// </summary>
public sealed class FlowsServiceEnv : IAsyncDisposable
{
    public static readonly string[] AllPermissions = ["flows:read", "flows:edit", "flows:publish", "flows:run", "flows:admin"];

    public readonly FakeTimeProvider Time;
    public readonly InMemoryFlowsStore Raw = new();
    public readonly CountingFlowsStore Store;
    public readonly FlowStepRegistry Registry = new();
    public readonly CompiledCache Compiled;
    public readonly CliEventBus Bus = new();

    /// <summary>The event catalog of the server: the core declares its events (none publishable), as a real server does.</summary>
    public readonly Qodalis.Cli.Events.CliEventCatalog EventCatalog = MakeCatalog();

    private static Qodalis.Cli.Events.CliEventCatalog MakeCatalog()
    {
        var catalog = new Qodalis.Cli.Events.CliEventCatalog();
        catalog.Add("core", [new Qodalis.Cli.Abstractions.Events.CliEventDeclaration("command:executed", "A command ran", "Commands", "audit:read")]);
        return catalog;
    }
    public readonly EchoExecutor Executor = new();
    public readonly HttpStub Http;
    public readonly FlowsServiceSettings Settings;
    public readonly FlowEngine Engine;
    public readonly FlowWorker Worker;
    public readonly FlowsService Service;
    public readonly FlowActionsService Actions;
    public readonly FlowTasksService Tasks;
    public readonly FlowSubflowService Subflows;
    public readonly FlowEventWaiters Waiters;
    public readonly IReadOnlyDictionary<string, string> Secrets;
    public readonly IReadOnlyDictionary<string, List<string>> People;

    /// <summary>Delivers a signal result <c>{ port?, output?, vars?, error?: { code, message } }</c> to the waiting step of a node of a run (the visit it is parked at).</summary>
    public Func<string, string, JsonObject?, Task>? Signal { get; set; }

    /// <summary>The user <c>by</c> completes the task of a node of a run with an outcome and values: as a person who holds <c>flows:tasks</c> and is in the groups of the case's <c>people</c>.</summary>
    public Func<string, string, string, string, JsonObject?, Task>? CompleteTask { get; set; }

    /// <summary>An administrator cancels the task of a node.</summary>
    public Func<string, string, Task>? CancelTask { get; set; }

    /// <summary>Every task of a run as <c>{ nodeId, status, outcome? }</c>, oldest first.</summary>
    public Func<string, Task<IReadOnlyList<JsonObject>>>? TasksOf { get; set; }

    /// <summary>Sweeps expired tasks and reminders; called while settling.</summary>
    public Func<Task>? SweepTasks { get; set; }

    /// <summary>The accounts of the case's <c>people</c> (user to groups) as the directory of the users plugin would answer.</summary>
    private sealed class PeopleDirectory(IReadOnlyDictionary<string, List<string>> people) : IFlowTaskDirectory
    {
        public Task<IReadOnlyList<string>> GroupsOfAsync(string userIdOrName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(people.TryGetValue(userIdOrName, out var groups) ? groups : []);

        public Task<IReadOnlyList<string>> ResolvePeopleAsync(IReadOnlyList<string> users, IReadOnlyList<string> groups, CancellationToken cancellationToken = default)
        {
            var ids = people.Keys.Where(u => users.Contains(u, StringComparer.OrdinalIgnoreCase) || people[u].Any(g => groups.Contains(g, StringComparer.OrdinalIgnoreCase))).ToList();
            ids.AddRange(users.Where(u => !people.ContainsKey(u)));
            return Task.FromResult<IReadOnlyList<string>>([.. ids.Distinct()]);
        }
    }

    public FlowsServiceEnv(FlowsServiceEnvOptions? options = null)
    {
        options ??= new FlowsServiceEnvOptions();
        Time = new FakeTimeProvider(options.Start);
        Store = new CountingFlowsStore(Raw);
        Secrets = options.Secrets ?? [];
        People = options.People ?? [];
        Http = new HttpStub(options.Http);
        var httpDeps = new FlowHttpDeps { Action = new HttpActionDeps { Handler = Http }, AllowedHosts = () => ["stub.test"] };
        Settings = new FlowsServiceSettings
        {
            MaxRunSeconds = (int?)options.Settings?["maxRunSeconds"]?.GetValue<double>() ?? options.MaxRunSeconds, WorkerIntervalMs = 2000, MaxParallelRuns = 10,
            MaxRunDays = (int?)options.Settings?["maxRunDays"]?.GetValue<double>(), MaxRunSteps = (int?)options.Settings?["maxRunSteps"]?.GetValue<double>(),
        };
        FlowBuiltInSteps.Register(Registry, () => true, new FlowStepDeps { Executor = Executor, Http = httpDeps, EventBus = Bus, Catalog = EventCatalog });
        Registry.Register(new FlowStepType
        {
            Type = "demo.park", Title = "Park", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = (_, _) => Task.FromResult(FlowStepResult.WaitForSignal(note: new JsonObject { ["parked"] = true })),
        }, "demo");
        // Like demo.park, but the signal arrives while the step still executes (before the run is parked): the step signals itself
        Registry.Register(new FlowStepType
        {
            Type = "demo.park_early", Title = "Park after an early signal", Group = "demo", Ports = ["out"], ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Execute = async (ctx, ct) =>
            {
                await Service!.SignalAsync(ctx.RunId, ctx.NodeId, Math.Max(ctx.Visit, 1), new FlowSignalResult("out", new JsonObject { ["early"] = true }), ct);
                return FlowStepResult.WaitForSignal(note: new JsonObject { ["parked"] = true });
            },
        }, "demo");
        Tasks = new FlowTasksService(new FlowTasksServiceOptions
        {
            Store = Store, EventBus = Bus, TimeProvider = Time, Directory = () => new PeopleDirectory(People),
            Signal = (runId, nodeId, visit, result, ct) => Service!.SignalAsync(runId, nodeId, visit, result, ct),
        });
        Registry.Register(FlowTaskStep.Create(Tasks), "flows");
        Subflows = new FlowSubflowService(() => Service!, Store, Time);
        Waiters = new FlowEventWaiters(() => Service!, Store, Bus, Time);
        Registry.Register(Registry.Get("control.subflow")! with { Execute = Subflows.Execute }, "flows");
        Registry.Register(Registry.Get("control.waitForEvent")! with { Execute = Waiters.Execute }, "flows");
        Compiled = new CompiledCache(Registry);
        var secrets = FlowSecrets.CreateResolver(new FlowSecretSources { Host = name => Secrets.GetValueOrDefault(name), Env = new Dictionary<string, string?>() });
        FlowWorker? worker = null;
        Engine = new FlowEngine(new FlowEngineOptions
        {
            Store = Store, Registry = Registry, Compiled = Compiled, EventBus = Bus, TimeProvider = Time, Settings = Settings, Secrets = secrets, Wake = after => worker?.Wake(after), Logger = options.Logger,
            BeforeRunEnd = async (run, flags) =>
            {
                if (flags.Task) await Tasks.RunEndedAsync(run.Id);
                await Subflows.RunEndedAsync(run, flags);
            },
            OnRunEnd = (run, flags) =>
            {
                if (flags.Task) Tasks.RunEnded(run.Id);
            },
        });
        Worker = worker = new FlowWorker(new FlowWorkerOptions { Store = Store, Engine = Engine, TimeProvider = Time, Settings = Settings, Limits = Compiled.MaxConcurrentRuns });
        Service = new FlowsService(new FlowsServiceOptions
        {
            Store = Store, Registry = Registry, EventBus = Bus, TimeProvider = Time, Settings = Settings, Logger = options.Logger,
            HasPermission = _ => true, CommandPermissions = command => Executor.RequiredPermissions(command), CloseRunTasks = id => Tasks.RunEndedAsync(id),
        });
        Service.ActorMatcher = (caller, actors, ct) => Tasks.MatchesAsync(caller, actors, ct);
        Actions = new FlowActionsService(new FlowActionsServiceOptions
        {
            Store = Store, Registry = Registry, EventBus = Bus, TimeProvider = Time, Secrets = secrets, OnChanged = Compiled.Clear,
            Steps = new FlowActionStepDeps { Executor = () => Executor, Http = () => httpDeps, Flows = () => new FlowActionFlows(Service) },
        });
    }

    public Task StartAsync()
    {
        Signal = async (runId, nodeId, result) =>
        {
            var rows = (await Service.StepsAsync(SystemCaller, runId, new FlowQuery { Size = "100" })).Items;
            var visit = rows.LastOrDefault(r => r.NodeId == nodeId && r.Status == FlowRunStepStatuses.Waiting)?.Visit ?? 1;
            var error = result?["error"] is JsonObject e ? new FlowStepErrorInfo((string)e["code"]!, (string)e["message"]!) : null;
            await Service.SignalAsync(runId, nodeId, visit, new FlowSignalResult((string?)result?["port"], result?["output"]?.DeepClone(), (JsonObject?)result?["vars"]?.DeepClone(), error));
        };
        async Task<FlowTaskRecord> Find(string runId, string nodeId, params string[] statuses) =>
            (await Raw.ListTasksAsync(new FlowTaskQuery { Run = runId, Status = statuses.Length > 0 ? statuses : null, Paging = FlowPageRequest.All })).Items.OrderBy(t => t.CreatedAt, StringComparer.Ordinal).Last(t => t.NodeId == nodeId);
        CompleteTask = async (runId, nodeId, by, outcome, values) =>
        {
            var task = await Find(runId, nodeId, FlowTaskStatuses.Open);
            var body = new JsonObject { ["outcome"] = outcome };
            if (values != null) body["values"] = values.DeepClone();
            await Tasks.CompleteAsync(new CliPrincipal(by, by, [FlowTasks.Permission]), task.Id, body);
        };
        CancelTask = async (runId, nodeId) => await Tasks.CancelAsync(SystemCaller, (await Find(runId, nodeId, FlowTaskStatuses.Open)).Id);
        TasksOf = async runId => [.. (await Raw.ListTasksAsync(new FlowTaskQuery { Run = runId, Paging = FlowPageRequest.All })).Items.OrderBy(t => t.CreatedAt, StringComparer.Ordinal)
            .Select(t =>
            {
                var row = new JsonObject { ["nodeId"] = t.NodeId, ["status"] = t.Status };
                if (t.Outcome != null) row["outcome"] = t.Outcome;
                return row;
            })];
        SweepTasks = async () => await Tasks.SweepAsync();
        return Task.WhenAll(Actions.StartAsync(TimeSpan.Zero), Waiters.StartAsync());
    }

    private static readonly CliPrincipal SystemCaller = FlowsService.SystemCaller;

    public async ValueTask DisposeAsync()
    {
        await Worker.DrainAsync();
        await Tasks.DisposeAsync();
        await Waiters.DisposeAsync();
        await Subflows.DisposeAsync();
        await Actions.DisposeAsync();
        Worker.Dispose();
    }

    // ------------------------------------------------------------------ the clock

    /// <summary>`30s`, `5m`, `2h`, `3d`.</summary>
    public static TimeSpan Duration(string text)
    {
        var m = Regex.Match(text, @"^(\d+(?:\.\d+)?)([smhd])$");
        if (!m.Success) throw new ArgumentException($"not a duration: {text}");
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch { "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), "h" => TimeSpan.FromHours(n), _ => TimeSpan.FromDays(n) };
    }

    public void Advance(TimeSpan span) => Time.Advance(span);

    // ------------------------------------------------------------------ settling

    private long Progress() => Store.Calls.Count(c => c is not (nameof(IFlowsStore.ClaimRunsAsync) or nameof(IFlowsStore.DueTasksAsync) or nameof(IFlowsStore.RemindableTasksAsync)));

    private async Task<bool> BusyAsync()
    {
        if (Worker.Running > 0 || Waiters.Pending > 0 || Subflows.Pending > 0) return true;
        var runs = await Raw.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 1000) });
        var now = FlowTime.Iso(Time.Peek);
        foreach (var row in runs.Items)
        {
            if (row.Status is FlowRunStatuses.Queued or FlowRunStatuses.Running) return true;
            if (row.Status == FlowRunStatuses.Waiting && (await Raw.GetRunAsync(row.Id))?.WakeAt is { } wake && string.CompareOrdinal(wake, now) <= 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Lets everything settle: ticks the worker (a run waiting for another one needs it to claim that one) until every run is finished or waiting for something that
    /// is not due, sweeps the tasks and resumes due waits. The clock is pushed to a timer only when nothing happens for a few real milliseconds, and only to timers
    /// at most two seconds away (the polls of the engine): a wait of days is never reached by settling, only by <see cref="Advance"/>.
    /// <paramref name="timeoutMs"/> only keeps a run that never settles from hanging the test run: the real work takes milliseconds, but a test process
    /// that is busy with hundreds of other tests (the whole suite runs in one process) can leave it waiting for threads for tens of seconds.
    /// </summary>
    public async Task SettleAsync(int timeoutMs = 180_000)
    {
        var watch = Stopwatch.StartNew();
        using var stop = new CancellationTokenSource();
        var ticker = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Worker.TickAsync();
                    if (SweepTasks != null) await SweepTasks();
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                }
                await Task.Delay(2);
            }
        });
        try
        {
            var calm = 0;
            var last = Progress();
            while (true)
            {
                await Task.Delay(3);
                if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("stuck: the runs did not settle");
                var busy = await BusyAsync();
                var now = Progress();
                if (now != last)
                {
                    last = now;
                    calm = 0;
                    continue;
                }
                calm++;
                if (!busy)
                {
                    if (calm >= 6) return;
                    continue;
                }
                if (calm >= 8 && Time.NextDue is { } due && due - Time.Peek <= TimeSpan.FromSeconds(2))
                {
                    Time.Advance(due > Time.Peek ? due - Time.Peek : TimeSpan.Zero);
                    calm = 0;
                }
            }
        }
        finally
        {
            await stop.CancelAsync();
            await ticker;
            await Worker.SettleAsync();
        }
    }
}
