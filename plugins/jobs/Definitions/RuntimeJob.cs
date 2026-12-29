using System.Text.Json.Nodes;
using System.Text.Json;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Security;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>What a runtime job uses of the server: all looked up when a job runs (the flows plugin may mount after this one).</summary>
public sealed class RuntimeJobDeps
{
    public Func<ICliPluginCommandExecutor?> Executor { get; init; } = () => null;

    /// <summary>The seam the flows plugin implements; null without it.</summary>
    public Func<IRunActionHost?> Flows { get; init; } = () => null;

    public Func<IQdNotifications?> Notifications { get; init; } = () => null;
    public Func<IReadOnlyList<string>> HttpAllowedHosts { get; init; } = () => [];
    public HttpActionDeps? Http { get; init; }
}

/// <summary>The event that started the current run of an <c>on_event</c> job.</summary>
public sealed record JobEventInfo(string Type, string? Id, IReadOnlyDictionary<string, object?> Data, DateTime Timestamp, string Source);

/// <summary>A job built from a definition (contract section 17), run by the scheduler as <c>def:&lt;name&gt;</c>.</summary>
public sealed class RuntimeJob(JsonObject definition, int? definitionVersion, RuntimeJobDeps deps, string jobId, string origin = JobOrigins.Ui) : IQdJob
{
    private JobEventInfo? _lastEvent;

    public JsonObject Definition { get; } = definition;
    public int? DefinitionVersion { get; } = definitionVersion;
    public string Origin { get; } = origin;
    public string Name => Text(Definition["name"]);
    public string Kind => JobDefinitionModel.KindOf(Definition);

    /// <summary>The event the next run starts for (set by the service for an <c>on_event</c> job).</summary>
    public void SetEvent(JobEventInfo? e) => Volatile.Write(ref _lastEvent, e);

    private static string Text(JsonNode? n) => FlowExpression.IsString(n, out var s) ? s : "";

    /// <summary>The caller a runtime job runs as: <c>job:&lt;name&gt;</c> with the definition's permissions.</summary>
    public static QdPrincipal CallerOf(string name, IEnumerable<string> permissions) => new($"job:{name}", $"job:{name}", [.. permissions]);

    /// <inheritdoc />
    public JsonArray? Params => Definition["params"] as JsonArray;

    public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken) => RunAsync(context, context.Params ?? ParamsOf(null), cancellationToken);

    /// <summary>The values of a run: the definition's parameters with their defaults (a scheduled run has nobody to give any).</summary>
    private JsonObject ParamsOf(JsonObject? given) => ParameterList.Check(Definition["params"], given);

    /// <summary>Runs the job with explicit parameter values (a test run, a trigger); the values are checked by the caller.</summary>
    public async Task RunAsync(IQdJobExecutionContext context, JsonObject paramValues, CancellationToken ct)
    {
        context.Properties["kind"] = Kind;
        if (DefinitionVersion != null) context.Properties["definitionVersion"] = DefinitionVersion.Value;
        if (paramValues.Count > 0) context.Properties["params"] = paramValues.DeepClone();
        var e = Interlocked.Exchange(ref _lastEvent, null);
        if (e != null)
        {
            context.Logger.Info($"Started by the event {e.Type}");
            context.Properties["event"] = e.Id != null ? new Dictionary<string, object?> { ["type"] = e.Type, ["id"] = e.Id } : new Dictionary<string, object?> { ["type"] = e.Type };
        }
        try
        {
            await RunInnerAsync(context, paramValues, e, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Failed(context, ex);
            throw;
        }
        deps.Notifications()?.Resolve(FailedKey(Name));
    }

    public static string FailedKey(string name) => $"jobs:failed:{name}";

    /// <summary>The system notification of a run that failed for good (the last retry).</summary>
    private void Failed(IQdJobExecutionContext context, Exception ex)
    {
        if (!(Definition["notifyOnFailure"] is { } n && FlowExpression.IsBool(n, out var on) && on)) return;
        var times = Definition["retry"] is JsonObject r && FlowExpression.IsNumber(r["times"], out var t) ? (int)t : 0;
        if (context.RetryAttempt < times) return;
        NotifyFailure(deps.Notifications(), Definition, ex.Message);
    }

    /// <summary>Raises the failure notification of a job (key <c>jobs:failed:&lt;name&gt;</c>).</summary>
    public static void NotifyFailure(IQdNotifications? notifications, JsonObject def, string message)
    {
        if (notifications == null) return;
        var name = Text(def["name"]);
        var title = Text(def["title"]) is { Length: > 0 } t ? t : name;
        var heading = $"Job {title} failed";
        notifications.Notify(new QdNotificationInput
        {
            Key = FailedKey(name), Kind = "jobs.failed", Severity = QdNotificationSeverities.Error,
            Title = heading.Length > 200 ? heading[..200] : heading,
            Message = message.Length > 2000 ? message[..2000] : message,
            Link = $"/jobs/{Uri.EscapeDataString($"def:{name}")}", RequiredPermission = JobsPermissions.Read,
            Data = new JsonObject { ["job"] = name },
        });
    }

    private static string Brief(JsonNode? value, int max = 500)
    {
        var text = value == null ? "" : FlowExpression.IsString(value, out var s) ? s : value.ToJsonString();
        return text.Length > max ? text[..max] + "..." : text;
    }

    private async Task RunInnerAsync(IQdJobExecutionContext context, JsonObject paramValues, JobEventInfo? e, CancellationToken ct)
    {
        var host = deps.Flows();
        var scope = host?.SecretScope();
        Func<string, string> mask = scope?.Mask ?? (t => t);
        var raw = context.Logger;
        var log = new MaskedLog(raw, mask);
        var executionId = context.ExecutionId ?? jobId;
        // Every text of `run` is a template over the job's own values; without the flows plugin there are no secrets
        var templates = new JsonObject
        {
            ["params"] = paramValues.DeepClone(),
            ["job"] = new JsonObject { ["id"] = jobId, ["name"] = Name },
            ["run"] = new JsonObject { ["id"] = executionId },
        };
        if (e != null)
            templates["event"] = new JsonObject
            {
                ["type"] = e.Type, ["id"] = e.Id, ["data"] = JsonSerializer.SerializeToNode(e.Data) ?? new JsonObject(),
                ["timestamp"] = FlowTimeText(e.Timestamp), ["source"] = e.Source,
            };
        // Only a command or an HTTP job reads secrets (contract 22.2); a command line is rendered word by word
        var options = new FlowEvalOptions { SecretResolver = JobDefinitionModel.SecretKinds.Contains(Kind) ? scope?.Resolve : null };
        var commandSchema = new JsonObject { ["properties"] = new JsonObject { ["commands"] = new JsonObject { ["items"] = new JsonObject { ["format"] = "command" } } } };
        JsonNode? Render(JsonNode? value, JsonObject? schema = null)
        {
            try
            {
                return FlowExpression.RenderConfig(value, schema, templates, options);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"run: {ex.Message}");
            }
        }
        var run = (JsonObject)Definition["run"]!.DeepClone();
        var with = run["with"];
        run.Remove("with");
        var rendered = (JsonObject)Render(run, commandSchema)!;
        if (with != null)
        {
            var schema = host?.Catalog().FirstOrDefault(c => c.Type == rendered["type"]?.GetValue<string>())?.ConfigSchema;
            rendered["with"] = Render(with, schema);
        }
        try
        {
            await RunKindAsync(rendered, context, log, host, ct);
            // a run cancelled (the cancel policy, a stop, the timeout) is not a completed one, whatever the action did with the signal
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && mask(ex.Message) != ex.Message)
        {
            // The failure is stored and shown: what a secret rendered into never leaves
            throw new InvalidOperationException(mask(ex.Message));
        }
    }

    private static string FlowTimeText(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class MaskedLog(IQdJobLogger inner, Func<string, string> mask)
    {
        public void Info(string m) => inner.Info(mask(m));
        public void Error(string m) => inner.Error(mask(m));
        public void Warning(string m) => inner.Warning(mask(m));
    }

    private async Task RunKindAsync(JsonObject run, IQdJobExecutionContext context, MaskedLog log, IRunActionHost? host, CancellationToken ct)
    {
        var permissions = Definition["permissions"] is JsonArray list ? list.Select(p => Text(p)).ToList() : [];
        var caller = CallerOf(Name, permissions);
        var type = Text(run["type"]);
        if (type == RunKinds.Command)
        {
            var executor = deps.Executor() ?? throw new InvalidOperationException("the command executor is not available on this server");
            var failures = new List<string>();
            var continueOnError = run["continueOnError"] is { } c && FlowExpression.IsBool(c, out var b) && b;
            foreach (var command in (run["commands"] as JsonArray)?.Select(x => Text(x)) ?? [])
            {
                if (ct.IsCancellationRequested) return;
                log.Info($"$ {command}");
                var result = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = [command] }, caller, ct);
                if (result.Text.Length > 0) log.Info(result.Text);
                if (result.ExitCode == 0) continue;
                log.Error($"exit code {result.ExitCode}");
                failures.Add($"{command} (exit code {result.ExitCode})");
                if (!continueOnError) break;
            }
            if (failures.Count > 0) throw new InvalidOperationException($"command failed: {string.Join("; ", failures)}");
            return;
        }
        if (type == RunKinds.Http)
        {
            var method = (Text(run["method"]) is { Length: > 0 } m ? m : "GET").ToUpperInvariant();
            var url = Text(run["url"]);
            log.Info($"{method} {url}");
            var headers = new Dictionary<string, string>();
            if (run["headers"] is JsonObject given)
                foreach (var (name, value) in given)
                    if (value != null) headers[name] = FlowExpression.IsString(value, out var s) ? s : value.ToJsonString();
            var input = new HttpActionInput
            {
                Method = method, Url = url, Headers = headers, Body = run["body"]?.DeepClone(),
                ExpectStatus = run["expectStatus"] is JsonArray expect ? [.. expect.Where(x => x != null).Select(x => (object)x!.DeepClone())] : null,
                AllowedHosts = deps.HttpAllowedHosts(),
            };
            try
            {
                var answer = await HttpAction.RunAsync(deps.Http ?? new HttpActionDeps(), input, ct);
                log.Info($"HTTP {answer.Status}");
            }
            catch (QdActionException ex) when (ex.Code == "http_status")
            {
                log.Error(ex.Message);
                throw;
            }
            return;
        }
        if (host == null) throw new InvalidOperationException($"the flows plugin is not installed, so this {(type == RunKinds.Flow ? "flow" : type)} job cannot run");
        if (type == RunKinds.Flow)
        {
            // The job may follow the run it started: reading it is part of that
            var flowsCaller = new QdPrincipal(caller.UserId, caller.UserName, [.. caller.Permissions, "flows:read"]);
            var flow = Text(run["flow"]);
            var written = (Definition["run"] as JsonObject)?["flow"];
            var started = await host.StartFlowRunAsync(flow, run["input"] as JsonObject, flowsCaller, ct, FlowExpression.IsString(written, out var writtenFlow) && writtenFlow.Contains("{{", StringComparison.Ordinal));
            log.Info($"Started flow run {started}");
            context.Properties["flowRunId"] = started;
            if (run["wait"] is { } w && FlowExpression.IsBool(w, out var wait) && !wait) return;
            var finished = await host.WaitForFlowRunAsync(flowsCaller, started, ct);
            if (ct.IsCancellationRequested)
            {
                try { await host.CancelFlowRunAsync(flowsCaller, started, CancellationToken.None); } catch (Exception) { /* the run may be over */ }
                log.Warning($"Cancelled flow run {started}");
                return;
            }
            log.Info($"Flow run {started}: {finished.Status}");
            if (finished.Status != "completed")
                throw new InvalidOperationException($"the flow run {started} {finished.Status}{(finished.ErrorMessage != null ? $": {finished.ErrorMessage}" : "")}");
            return;
        }
        var with = run["with"] as JsonObject ?? new JsonObject();
        try
        {
            log.Info($"{type} {Brief(with)}");
            var output = await host.RunStepAsync(type, with, caller, $"job:{Name}", context.ExecutionId, ct);
            log.Info($"{type}: ok{(output == null ? "" : " " + Brief(output))}");
        }
        catch (FlowStepException ex)
        {
            throw new InvalidOperationException($"{type} failed ({ex.Code}): {ex.Message}");
        }
    }
}
