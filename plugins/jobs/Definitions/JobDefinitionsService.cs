using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Security;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>What the definitions service needs.</summary>
public sealed class JobDefinitionsOptions
{
    public required QdJobScheduler Scheduler { get; init; }
    public required IQdJobDefinitionStore Store { get; init; }
    public required RuntimeJobDeps Deps { get; init; }
    public IQdEventBus? EventBus { get; init; }

    /// <summary>The event catalog: what a type's audience says about the jobs that may be started by it (contract 3A.1).</summary>
    public Func<IQdEventCatalog?>? Catalog { get; init; }
    public Func<AuditEntry, CancellationToken, Task>? Audit { get; init; }
    public ILogger? Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Whether the caller may use the named secret (the rules of the vault, in their own view): a job that newly reads one they may not use is refused.</summary>
    public Func<QdPrincipal, string, bool>? SecretUse { get; init; }
}

/// <summary>The query of a list: strings as they came in the URL (the service says what is wrong with them).</summary>
public sealed class JobQuery
{
    public string? Page { get; init; }
    public string? Size { get; init; }
    public string? Q { get; init; }
    public string? Origin { get; init; }
}

/// <summary>A runtime job as the API answers it.</summary>
public sealed record JobDefinitionView(string Id, string Name, string Origin, string Kind, int Revision, bool Enabled, int? DefinitionVersion, JsonObject Definition, string? OriginSource = null, string? OriginDetail = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id, ["name"] = Name, ["origin"] = Origin, ["kind"] = Kind, ["revision"] = Revision, ["enabled"] = Enabled };
        if (DefinitionVersion != null) o["definitionVersion"] = DefinitionVersion.Value;
        o["definition"] = Definition.DeepClone();
        if (OriginSource != null) o["originSource"] = OriginSource;
        if (OriginDetail != null) o["originDetail"] = OriginDetail;
        return o;
    }
}

/// <summary>The finished test run of a job.</summary>
public sealed record JobTestResult(string Status, long Duration, string? Error, IReadOnlyList<(string Timestamp, string Level, string Message)> Logs)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["status"] = Status, ["duration"] = Duration };
        if (Error != null) o["error"] = Error;
        o["logs"] = new JsonArray([.. Logs.Select(l => (JsonNode?)new JsonObject { ["timestamp"] = l.Timestamp, ["level"] = l.Level, ["message"] = l.Message })]);
        return o;
    }
}

/// <summary>
/// Jobs defined at runtime (contract section 17): the definitions of the Console, API, terminal and files, kept in a store, registered on the scheduler as
/// <c>def:&lt;name&gt;</c> and run by <see cref="RuntimeJob"/>. Every decision (permissions, limits, errors) is here; the API, the commands and the MCP tools are thin over it.
/// </summary>
public sealed class JobDefinitionsService : IDisposable
{
    /// <summary>Who may do everything: files and code.</summary>
    public static readonly QdPrincipal SystemCaller = new("system", "system", ["*"]);

    public const int MaxDefinitionBytes = 64 * 1024;
    public const int MaxYamlBytes = 256 * 1024;

    private sealed record Registered(RuntimeJob Job, string Origin, int Revision, string? OriginSource, string? OriginDetail);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly JobDefinitionsOptions _options;
    private readonly IQdJobDefinitionStore _store;
    private readonly QdJobScheduler _scheduler;
    private readonly IQdEventBus? _bus;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, Registered> _runtimes = new(StringComparer.Ordinal);
    private IDisposable? _subscription;
    private IQdEventBus? _subscribedTo;
    private bool _disposed;

    public JobDefinitionsService(JobDefinitionsOptions options)
    {
        _options = options;
        _store = options.Store;
        _scheduler = options.Scheduler;
        _bus = options.EventBus.ForSource(JobsEvents.Source);
        _time = options.TimeProvider ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ helpers

    private DateTimeOffset UtcNow => _time.GetUtcNow();

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private string Now() => Iso(UtcNow);

    private static void Require(QdPrincipal caller, string permission)
    {
        if (!caller.Can(permission)) throw JobDefinitionException.Forbidden(permission);
    }

    private static string Actor(QdPrincipal caller) => !string.IsNullOrEmpty(caller.UserName) ? caller.UserName : !string.IsNullOrEmpty(caller.UserId) ? caller.UserId : "system";

    private async Task AuditAsync(string evt, QdPrincipal caller, string name, string details, Dictionary<string, object?>? properties, CancellationToken ct)
    {
        if (_options.Audit == null) return;
        try
        {
            var actor = Actor(caller);
            await _options.Audit(new AuditEntry
            {
                Timestamp = UtcNow.ToUnixTimeMilliseconds(), Event = evt, Username = actor, UserId = caller.UserId, Actor = actor, ActorId = caller.UserId,
                Target = $"job:{name}", Details = details, Properties = properties,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("jobs: audit failed: {Message}", ex.Message);
        }
    }

    private async Task PublishAsync(string type, Dictionary<string, object?> data, CancellationToken ct)
    {
        if (_bus == null) return;
        try
        {
            await _bus.PublishAsync(type, data, QdEventAudience.WithPermission(JobsPermissions.Read), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // an event nobody hears is not a failure
        }
    }

    private static (int Skip, int Size) Paging(JobQuery query)
    {
        static int Whole(string? raw, string name, int min, int max, int fallback)
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            if (!raw.All(char.IsAsciiDigit) || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                throw JobDefinitionException.InvalidField(name, $"{name} must be a whole number from {min} to {max}");
            return n;
        }
        var page = Whole(query.Page, "page", 1, 1_000_000, 1);
        var size = Whole(query.Size, "size", 1, 100, 20);
        return ((page - 1) * size, size);
    }

    /// <summary>What validation may ask of the flows plugin, now (it may mount after this plugin).</summary>
    private RunKindContext Context(bool defer = false) => new(_options.Deps.Flows(), defer);

    /// <summary>The definition of a request: an object of a sane size, canonical.</summary>
    private static JsonObject DefinitionOf(JsonNode? raw)
    {
        if (raw is not JsonObject o) throw JobDefinitionException.InvalidField("definition", "definition must be an object (name, run, ...)");
        if (Encoding.UTF8.GetByteCount(o.ToJsonString(Relaxed)) > MaxDefinitionBytes) throw JobDefinitionException.InvalidField("definition", $"a job definition is at most {MaxDefinitionBytes / 1024} KB");
        return JobDefinitionModel.Canonicalize(o);
    }

    /// <summary>Throws 400 <c>flows_required</c> or <c>invalid_definition</c> for the errors of a definition; answers the warnings.</summary>
    private List<JobIssue> Check(JsonObject definition)
    {
        var issues = JobDefinitionModel.Validate(definition, Context());
        if (issues.FirstOrDefault(i => i.Code == "flows_required") is { } needed) throw JobDefinitionException.FlowsRequired(needed.Message);
        if (JobDefinitionModel.HasErrors(issues)) throw JobDefinitionException.InvalidDefinition([.. issues.Where(i => i.Severity == "error")]);
        return [.. issues.Where(i => i.Severity != "error")];
    }

    private static List<string> PermissionsOf(JsonObject definition) => definition["permissions"] is JsonArray a ? [.. a.Select(p => FlowExpression.IsString(p, out var s) ? s : "")] : [];

    /// <summary>The secrets the templates of a job's <c>run</c> read.</summary>
    private static HashSet<string> SecretsRead(JsonObject definition)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? value)
        {
            if (FlowExpression.IsString(value, out var text))
            {
                if (!text.Contains("{{", StringComparison.Ordinal)) return;
                try
                {
                    foreach (var part in FlowExpression.ParseTemplate(text).Parts)
                        if (part.Node != null && FlowExpression.SecretNameRead(part.Node) is { } name) names.Add(name);
                }
                catch (FlowExpressionException)
                {
                    // an unparseable text is reported by validation
                }
            }
            else if (value is JsonArray array) foreach (var item in array) Walk(item);
            else if (value is JsonObject obj) foreach (var (_, item) in obj) Walk(item);
        }
        Walk(definition["run"]);
        return names;
    }

    /// <summary>
    /// A person who saves a job may only keep a read of a secret they may not use themselves (the rules of the vault) where it was: every input of the run (all of <c>run</c>, which holds
    /// the templates) unchanged. A new, edited, moved or copied read is judged like a new one, by the rules whether or not the secret exists. One message for every refusal.
    /// </summary>
    private void CheckSecretUse(QdPrincipal caller, JsonObject definition, JsonObject? before)
    {
        var may = _options.SecretUse;
        if (may == null || ReferenceEquals(caller, SystemCaller)) return;
        var refused = SecretsRead(definition).Where(name => !may(caller, name)).ToList();
        if (refused.Count == 0) return;
        if (before != null && StableText(before["run"]) == StableText(definition["run"])) return;
        throw JobDefinitionException.InvalidField("definition", $"{Qodalis.Server.Abstractions.Secrets.QdSecretReferences.Refusal}: {refused[0]}");
    }

    /// <summary>A value as text with its keys in order (two values with the same content give the same text).</summary>
    private static string StableText(JsonNode? value) => value switch
    {
        JsonArray array => $"[{string.Join(',', array.Select(StableText))}]",
        JsonObject obj => $"{{{string.Join(',', obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{System.Text.Json.JsonSerializer.Serialize(p.Key)}:{StableText(p.Value)}"))}}}",
        null => "null",
        _ => value.ToJsonString(),
    };

    /// <summary>A user may not save a job that can do more than they can (files and code are trusted).</summary>
    private async Task CheckEscalationAsync(QdPrincipal caller, JsonObject definition, CancellationToken ct, JsonObject? before = null)
    {
        CheckSecretUse(caller, definition, before);
        var lacking = PermissionsOf(definition).Where(p => !caller.Can(p)).ToList();
        if (lacking.Count > 0) throw JobDefinitionException.PermissionEscalation(lacking);
        // A job of kind flow starts its flow without checking the flow's runners at run time: the saver must be one of them
        if (definition["run"] is JsonObject run && FlowExpression.IsString(run["type"], out var type) && type == RunKinds.Flow
            && FlowExpression.IsString(run["flow"], out var flow) && flow.Length > 0 && !flow.Contains("{{", StringComparison.Ordinal)
            && _options.Deps.Flows() is { } host && await host.MayRunFlowAsync(caller, flow, ct) == false)
            throw JobDefinitionException.RunnerEscalation(flow);
    }

    // ------------------------------------------------------------------ scheduler registration

    private static string Text(JsonNode? n) => FlowExpression.IsString(n, out var s) ? s : "";

    private QdJobOptions SchedulerOptions(JsonObject def)
    {
        var name = Text(def["name"]);
        var options = new QdJobOptions
        {
            Id = JobDefinitionModel.JobIdOf(name),
            Name = name,
            Description = Text(def["description"]) is { Length: > 0 } d ? d : Text(def["title"]) is { Length: > 0 } t ? t : name,
            Group = Text(def["group"]) is { Length: > 0 } g ? g : null,
            Tags = def["tags"] is JsonArray tags ? [.. tags.Select(t => Text(t))] : [],
            Enabled = !(def["enabled"] is { } e && FlowExpression.IsBool(e, out var on) && !on),
            MaxRetries = def["retry"] is JsonObject r && FlowExpression.IsNumber(r["times"], out var times) ? (int)times : 0,
        };
        if (def["schedule"] != null)
        {
            options.Schedule = Text(def["schedule"]);
            if (Text(def["timeZone"]) is { Length: > 0 } zone) options.TimeZone = zone;
        }
        if (def["interval"] != null && JobDefinitionModel.ParseIntervalMs(Text(def["interval"])) is { } ms) options.Interval = TimeSpan.FromMilliseconds(ms);
        if (def["retry"] is JsonObject retry)
        {
            if (Text(retry["delay"]) is { Length: > 0 } delay && JobDefinitionModel.ParseIntervalMs(delay) is { } dms) options.RetryDelay = TimeSpan.FromMilliseconds(dms);
            if (Text(retry["strategy"]) is { Length: > 0 } strategy) options.RetryStrategy = Enum.Parse<JobRetryStrategy>(strategy, true);
        }
        var timeout = Text(def["timeout"]) is { Length: > 0 } tt ? tt : JobDefinitionModel.DefaultTimeout;
        options.Timeout = TimeSpan.FromMilliseconds(JobDefinitionModel.ParseIntervalMs(timeout) ?? 300_000);
        options.OverlapPolicy = Text(def["overlap"]) is { Length: > 0 } overlap ? Enum.Parse<JobOverlapPolicy>(overlap, true) : JobOverlapPolicy.Skip;
        return options;
    }

    /// <summary>(Re)registers a job on the scheduler; its history stays (it is kept by job id).</summary>
    private void Register(JsonObject def, string origin, int revision, int? version, (string Id, string Detail)? source = null)
    {
        var name = Text(def["name"]);
        var id = JobDefinitionModel.JobIdOf(name);
        var job = new RuntimeJob((JsonObject)def.DeepClone(), version, _options.Deps, id, origin);
        lock (_lock)
        {
            ((IQdJobRegistry)_scheduler).Unregister(id);
            ((IQdJobRegistry)_scheduler).Register(job, SchedulerOptions(def));
            _runtimes[name] = new Registered(job, origin, revision, source?.Id, source?.Detail);
        }
    }

    private void Unregister(string name)
    {
        lock (_lock)
        {
            ((IQdJobRegistry)_scheduler).Unregister(JobDefinitionModel.JobIdOf(name));
            _runtimes.Remove(name);
        }
        _options.Deps.Notifications()?.Resolve(RuntimeJob.FailedKey(name));
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Loads the stored definitions and registers their jobs.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _store.ReadyAsync(ct);
        foreach (var record in await _store.ListAsync(ct))
        {
            if (_disposed) return;
            try
            {
                Register(record.Definition, JobOrigins.Ui, record.Revision, record.Version);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _options.Logger?.LogWarning("jobs: the definition {Name} could not be registered: {Message}", record.Name, ex.Message);
            }
        }
    }

    /// <summary>The group the <c>on_event</c> jobs are started through.</summary>
    public const string EventGroup = "jobs.events";

    private readonly HashSet<string> _warnedSkips = [];

    /// <summary>Tells the events subscribers service what an event did to a job (contract 27.1); set by the host once it has the handle.</summary>
    public Action<string, QdEventSubscriberOutcome>? Count { get; set; }

    /// <summary>Subscribes the <c>on_event</c> jobs to the server's event bus (once per bus).</summary>
    public void SetEventBus(IQdEventBus? bus)
    {
        if (bus == null || ReferenceEquals(_subscribedTo, bus)) return;
        StopListening();
        _subscribedTo = bus;
        // One handler of the group acts on each event, whichever copy took it (contract 8); a failure delivers the event again
        _subscription = bus.ForSource("jobs").Subscribe("*", OnEventAsync, QdEventGroupDeclarations.Apply(EventGroup, new QdEventSubscribeOptions { Group = EventGroup }));
    }

    /// <summary>What the group <c>jobs.events</c> does, for <c>GET /events/subscribers</c>: one entry per enabled job with an event trigger (read on every request).</summary>
    public IReadOnlyList<QdEventSubscriberDraft> EventSubscribers()
    {
        List<(string Name, Registered Job)> jobs;
        lock (_lock) jobs = [.. _runtimes.Select(r => (r.Key, r.Value))];
        var list = new List<QdEventSubscriberDraft>();
        foreach (var (name, registered) in jobs.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            var def = registered.Job.Definition;
            if (!FlowExpression.IsString(def["onEvent"], out var pattern) || (def["enabled"] is { } en && FlowExpression.IsBool(en, out var enabled) && !enabled)) continue;
            var id = JobDefinitionModel.JobIdOf(name);
            var title = FlowExpression.IsString(def["title"], out var t) && t.Length > 0 ? t : name;
            list.Add(new QdEventSubscriberDraft(QdEventSubscriberKinds.Job, pattern, id, title, $"/jobs/{Uri.EscapeDataString(id)}", ReadPermission: JobsPermissions.Read));
        }
        return list;
    }

    private void StopListening()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    public void Dispose()
    {
        _disposed = true;
        StopListening();
    }

    /// <summary>The group handler: returns when the jobs were handed to the scheduler; a failure of the scheduler throws and the event is delivered again.</summary>
    private Task OnEventAsync(QdEvent e, CancellationToken ct) => HandleEventAsync(e, ct);

    private async Task HandleEventAsync(QdEvent e, CancellationToken ct)
    {
        e.Data.TryGetValue("jobId", out var eventJob);
        var eventJobId = eventJob as string ?? (eventJob is JsonElement { ValueKind: JsonValueKind.String } je ? je.GetString() : null);
        if (e.Type == "job:timed_out" && eventJobId != null && eventJobId.StartsWith("def:", StringComparison.Ordinal))
        {
            Registered? timed;
            lock (_lock) _runtimes.TryGetValue(JobDefinitionModel.NameOfJobId(eventJobId), out timed);
            if (timed != null && timed.Job.Definition["notifyOnFailure"] is { } n && FlowExpression.IsBool(n, out var notify) && notify)
            {
                var timeout = Text(timed.Job.Definition["timeout"]) is { Length: > 0 } t ? t : JobDefinitionModel.DefaultTimeout;
                RuntimeJob.NotifyFailure(_options.Deps.Notifications(), timed.Job.Definition, $"the run exceeded its time limit ({timeout})");
            }
        }
        List<(string Name, Registered Job)> jobs;
        lock (_lock) jobs = [.. _runtimes.Select(r => (r.Key, r.Value))];
        var declared = _options.Catalog?.Invoke()?.Find(e.Type);
        // Types that never start automation (triggers: false, one user's) start no job
        if (declared != null && (!QdEventPolicy.Triggers(declared) || !QdEventPolicy.TriggerRequirement(declared).Ok)) return;
        foreach (var (name, registered) in jobs)
        {
            var def = registered.Job.Definition;
            var id = JobDefinitionModel.JobIdOf(name);
            if (!FlowExpression.IsString(def["onEvent"], out var pattern) || (def["enabled"] is { } en && FlowExpression.IsBool(en, out var enabled) && !enabled)) continue;
            if (!QdEventPattern.Matches(e.Type, pattern)) continue;
            // a job does not start itself through its own events
            if (eventJobId == id) continue;
            // A type whose audience names a permission (an internal one: events:admin) starts only a job that holds it
            var jobPermissions = def["permissions"] is JsonArray held ? held.Select(p => FlowExpression.IsString(p, out var text) ? text : "").Where(t => t.Length > 0).ToList() : [];
            if (QdEventPolicy.CheckTrigger(declared, p => Qodalis.Server.Security.QdPermissionMatcher.HasPermission(jobPermissions, p)) is { } refused)
            {
                bool first;
                lock (_lock) first = _warnedSkips.Add($"{name}:{e.Type}");
                if (first) _options.Logger?.LogWarning("jobs: {Name} is not started by {Type}: {Message}", name, e.Type, refused.Message);
                continue;
            }
            if (!_scheduler.Jobs.TryGetValue(id, out var reg) || reg.Status != JobStatus.Active) continue;
            if (FlowExpression.IsString(def["filter"], out var filter))
            {
                var host = _options.Deps.Flows();
                if (host == null)
                {
                    _options.Logger?.LogWarning("jobs: {Name} has a filter and the flows plugin is not installed: the event {Type} is ignored", name, e.Type);
                    continue;
                }
                try
                {
                    var context = new JsonObject
                    {
                        ["event"] = e.Type, ["data"] = JsonSerializer.SerializeToNode(e.Data), ["id"] = e.Id,
                        ["timestamp"] = Iso(new DateTimeOffset(DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc))), ["source"] = e.Source,
                    };
                    if (!host.Matches(filter, context)) continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Logger?.LogWarning("jobs: the filter of {Name} failed on {Type}: {Message}", name, e.Type, ex.Message);
                    continue;
                }
            }
            registered.Job.SetEvent(new JobEventInfo(e.Type, e.Id, e.Data, e.Timestamp, e.Source));
            try
            {
                await _scheduler.TriggerAsync(id, ct);
                Count?.Invoke(id, QdEventSubscriberOutcome.Started);
            }
            catch (InvalidOperationException ex)
            {
                // The scheduler refused (the job is running, the scheduler is stopping): not a failure to deliver again
                _options.Logger?.LogDebug("jobs: {Name} was not started by {Type}: {Message}", name, e.Type, ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Count?.Invoke(id, QdEventSubscriberOutcome.Failed);
                throw;
            }
        }
    }

    // ------------------------------------------------------------------ views

    private static JobDefinitionView ViewOf(JobDefinitionRecord r) =>
        new(JobDefinitionModel.JobIdOf(r.Name), r.Name, JobOrigins.Ui, JobDefinitionModel.KindOf(r.Definition), r.Revision, IsEnabled(r.Definition), r.Version, r.Definition);

    private static bool IsEnabled(JsonObject def) => !(def["enabled"] is { } e && FlowExpression.IsBool(e, out var on) && !on);

    private static JobDefinitionView FileView(string name, Registered r) =>
        new(JobDefinitionModel.JobIdOf(name), name, JobOrigins.File, JobDefinitionModel.KindOf(r.Job.Definition), r.Revision, IsEnabled(r.Job.Definition), null, r.Job.Definition, r.OriginSource, r.OriginDetail);

    /// <summary>A runtime job by id (<c>def:&lt;name&gt;</c>) or name: from the store, or a file job.</summary>
    private async Task<(JobDefinitionView View, JobDefinitionRecord? Record)> FindAsync(string idOrName, CancellationToken ct)
    {
        var name = JobDefinitionModel.NameOfJobId(idOrName);
        Registered? file;
        lock (_lock) _runtimes.TryGetValue(name, out file);
        if (file is { Origin: JobOrigins.File }) return (FileView(name, file), null);
        var record = await _store.GetAsync(name, ct);
        if (record != null) return (ViewOf(record), record);
        // a job of code with that id: it exists, it is not a runtime job
        if (_scheduler.Jobs.ContainsKey(idOrName)) throw JobDefinitionException.CodeJob();
        throw JobDefinitionException.NotFound();
    }

    // ------------------------------------------------------------------ reads

    public async Task<JsonObject> ListAsync(QdPrincipal caller, JobQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Read);
        query ??= new JobQuery();
        var (skip, size) = Paging(query);
        var q = query.Q?.Trim().ToLowerInvariant() ?? "";
        var origin = string.IsNullOrEmpty(query.Origin) ? null : query.Origin;
        var all = (await _store.ListAsync(ct)).Select(ViewOf).ToList();
        lock (_lock)
            foreach (var (name, registered) in _runtimes)
                if (registered.Origin == JobOrigins.File) all.Add(FileView(name, registered));
        var rows = all
            .Where(v => origin == null || v.Origin == origin)
            .Where(v => q.Length == 0 || new[] { v.Name, Text(v.Definition["title"]), Text(v.Definition["description"]), Text(v.Definition["group"]) }.Any(t => t.ToLowerInvariant().Contains(q, StringComparison.Ordinal)))
            .OrderBy(v => v.Name, StringComparer.Ordinal).ToList();
        var items = new JsonArray();
        foreach (var v in rows.Skip(skip).Take(size))
        {
            var o = new JsonObject { ["id"] = v.Id, ["name"] = v.Name };
            if (Text(v.Definition["title"]) is { Length: > 0 } title) o["title"] = title;
            if (Text(v.Definition["description"]) is { Length: > 0 } description) o["description"] = description;
            o["enabled"] = v.Enabled;
            o["origin"] = v.Origin;
            o["kind"] = v.Kind;
            o["revision"] = v.Revision;
            if (v.DefinitionVersion != null) o["definitionVersion"] = v.DefinitionVersion.Value;
            if (Text(v.Definition["group"]) is { Length: > 0 } group) o["group"] = group;
            if (v.OriginSource != null) o["originSource"] = v.OriginSource;
            if (v.OriginDetail != null) o["originDetail"] = v.OriginDetail;
            items.Add(o);
        }
        return new JsonObject { ["items"] = items, ["total"] = rows.Count };
    }

    public async Task<JobDefinitionView> GetAsync(QdPrincipal caller, string idOrName, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Read);
        return (await FindAsync(idOrName, ct)).View;
    }

    public async Task<JsonObject> VersionsAsync(QdPrincipal caller, string idOrName, JobQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Read);
        var (skip, size) = Paging(query ?? new JobQuery());
        var (view, record) = await FindAsync(idOrName, ct);
        if (record == null) return new JsonObject { ["items"] = new JsonArray(), ["total"] = 0 };
        var page = await _store.ListVersionsAsync(view.Name, skip, size, ct);
        return new JsonObject
        {
            ["items"] = new JsonArray([.. page.Items.Select(v =>
            {
                var o = new JsonObject { ["version"] = v.Version, ["savedAt"] = v.SavedAt, ["savedBy"] = v.SavedBy };
                if (!string.IsNullOrEmpty(v.Note)) o["note"] = v.Note;
                return (JsonNode?)o;
            })]),
            ["total"] = page.Total,
        };
    }

    public async Task<JsonObject> VersionAsync(QdPrincipal caller, string idOrName, int version, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Read);
        var (view, record) = await FindAsync(idOrName, ct);
        var found = record != null && version > 0 ? await _store.GetVersionAsync(view.Name, version, ct) : null;
        if (found == null) throw JobDefinitionException.NotFound("version");
        var o = new JsonObject { ["version"] = found.Version, ["savedAt"] = found.SavedAt, ["savedBy"] = found.SavedBy };
        if (!string.IsNullOrEmpty(found.Note)) o["note"] = found.Note;
        o["definition"] = found.Definition.DeepClone();
        return o;
    }

    // ------------------------------------------------------------------ writes

    private async Task<JobDefinitionRecord> SaveAsync(QdPrincipal caller, JsonObject definition, JobDefinitionRecord? existing, string? note, CancellationToken ct)
    {
        var now = Now();
        var by = Actor(caller);
        var version = (existing?.Version ?? 0) + 1;
        var name = Text(definition["name"]);
        var record = new JobDefinitionRecord(name, definition, (existing?.Revision ?? 0) + 1, version, existing?.CreatedAt ?? now, existing?.CreatedBy ?? by, now, by);
        var versionRecord = new JobDefinitionVersionRecord(name, version, (JsonObject)definition.DeepClone(), now, by, note);
        var ok = existing != null ? await _store.UpdateAsync(record, existing.Revision, versionRecord, ct) : await _store.InsertAsync(record, versionRecord, ct);
        if (!ok)
        {
            if (existing == null) throw JobDefinitionException.NameTaken(name);
            throw JobDefinitionException.Conflict((await _store.GetAsync(name, ct))?.Revision ?? existing.Revision);
        }
        Register(definition, JobOrigins.Ui, record.Revision, record.Version);
        return record;
    }

    /// <summary>What a save checks of the definition: its errors (throws), its warnings (returned), and that the saver may do what the job does. Writes nothing.</summary>
    private async Task<List<JobIssue>> CheckDefinitionAsync(QdPrincipal caller, JsonObject definition, CancellationToken ct, JsonObject? before = null)
    {
        var warnings = Check(definition);
        await CheckEscalationAsync(caller, definition, ct, before);
        return warnings;
    }

    /// <summary>
    /// What <see cref="CreateAsync"/> or <see cref="UpdateAsync"/> checks before it writes, for the job of this definition as it is saved now (a new one, or the stored
    /// one of that name, which <paramref name="expectedRevision"/> must match when given): the definition, its warnings, and the stored definition (null for a new
    /// job). A job of code is refused. Writes nothing.
    /// </summary>
    public async Task<(JsonObject Definition, List<JobIssue> Warnings, JsonObject? Current)> CheckSaveAsync(QdPrincipal caller, JsonNode? definitionNode, int? expectedRevision = null,
        CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        var definition = DefinitionOf(definitionNode);
        (JobDefinitionView View, JobDefinitionRecord? Record)? found = null;
        try
        {
            found = await FindAsync(Text(definition["name"]), ct);
        }
        catch (JobDefinitionException ex) when (ex.Code == "not_found")
        {
        }
        if (found == null) return (definition, await CheckDefinitionAsync(caller, definition, ct), null);
        var record = found.Value.Record ?? throw JobDefinitionException.CodeJob();
        if (expectedRevision != null && record.Revision != expectedRevision) throw JobDefinitionException.Conflict(record.Revision);
        return (definition, await CheckDefinitionAsync(caller, definition, ct, record.Definition), record.Definition);
    }

    public async Task<JobDefinitionView> CreateAsync(QdPrincipal caller, JsonNode? definitionNode, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        var definition = DefinitionOf(definitionNode);
        await CheckDefinitionAsync(caller, definition, ct);
        var name = Text(definition["name"]);
        lock (_lock)
            if (_runtimes.TryGetValue(name, out var taken) && taken.Origin == JobOrigins.File) throw JobDefinitionException.NameTaken(name);
        var record = await SaveAsync(caller, definition, null, null, ct);
        await AuditAsync("jobs.definition.create", caller, record.Name, $"Created job {record.Name}", new() { ["kind"] = JobDefinitionModel.KindOf(definition) }, ct);
        await PublishAsync("job:created", new() { ["jobId"] = JobDefinitionModel.JobIdOf(record.Name), ["name"] = record.Name, ["kind"] = JobDefinitionModel.KindOf(definition) }, ct);
        return ViewOf(record);
    }

    public async Task<JobDefinitionView> UpdateAsync(QdPrincipal caller, string idOrName, JsonNode? definitionNode, JsonNode? expectedRevision, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        if (!(FlowExpression.IsNumber(expectedRevision, out var expected) && expected == Math.Floor(expected) && expected >= 1))
            throw JobDefinitionException.InvalidField("expectedRevision", "expectedRevision must be the revision you loaded");
        var (view, record) = await FindAsync(idOrName, ct);
        if (record == null) throw JobDefinitionException.CodeJob();
        var definition = DefinitionOf(definitionNode);
        if (Text(definition["name"]) != record.Name) throw JobDefinitionException.InvalidField("name", "a job cannot be renamed: duplicate it under the new name");
        if (record.Revision != (int)expected) throw JobDefinitionException.Conflict(record.Revision);
        await CheckDefinitionAsync(caller, definition, ct, record.Definition);
        var saved = await SaveAsync(caller, definition, record, null, ct);
        await AuditAsync("jobs.definition.update", caller, saved.Name, $"Updated job {saved.Name} (version {saved.Version})", new() { ["version"] = saved.Version }, ct);
        await PublishAsync("job:updated", new() { ["jobId"] = view.Id, ["name"] = saved.Name, ["version"] = saved.Version }, ct);
        return ViewOf(saved);
    }

    public async Task RemoveAsync(QdPrincipal caller, string idOrName, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        var (view, record) = await FindAsync(idOrName, ct);
        if (record == null) throw JobDefinitionException.CodeJob();
        await _store.RemoveAsync(record.Name, ct);
        Unregister(record.Name);
        await AuditAsync("jobs.definition.delete", caller, record.Name, $"Deleted job {record.Name}", null, ct);
        await PublishAsync("job:deleted", new() { ["jobId"] = view.Id, ["name"] = record.Name }, ct);
    }

    public async Task<JobDefinitionView> RestoreAsync(QdPrincipal caller, string idOrName, int version, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        var (_, record) = await FindAsync(idOrName, ct);
        if (record == null) throw JobDefinitionException.CodeJob();
        var found = version > 0 ? await _store.GetVersionAsync(record.Name, version, ct) : null;
        if (found == null) throw JobDefinitionException.NotFound("version");
        var definition = JobDefinitionModel.Canonicalize(found.Definition);
        Check(definition);
        await CheckEscalationAsync(caller, definition, ct);
        var saved = await SaveAsync(caller, definition, record, $"Restored version {version}", ct);
        await AuditAsync("jobs.definition.restore", caller, saved.Name, $"Restored version {version} of job {saved.Name} as version {saved.Version}", new() { ["restored"] = version, ["version"] = saved.Version }, ct);
        await PublishAsync("job:updated", new() { ["jobId"] = JobDefinitionModel.JobIdOf(saved.Name), ["name"] = saved.Name, ["version"] = saved.Version }, ct);
        return ViewOf(saved);
    }

    /// <summary>The values of a test (or trigger) checked against the job's <c>params</c>, defaults applied: 400 <c>invalid_input</c> with the field.</summary>
    private static JsonObject CheckParams(JsonObject definition, JsonNode? given)
    {
        if (given != null && given is not JsonObject) throw JobDefinitionException.InvalidInput("params", "params must be an object");
        try
        {
            return ParameterList.Check(definition["params"], given);
        }
        catch (Qodalis.Server.Parameters.ParameterValuesException ex)
        {
            throw JobDefinitionException.InvalidInput(ex.Field, ex.Message);
        }
    }

    /// <summary>
    /// Runs the job now, outside its schedule and its history, as itself (<c>job:&lt;name&gt;</c>, its permissions), and answers the finished run with its log. Ends at
    /// the job's timeout (<c>timed_out</c>). Retries and the overlap policy do not apply.
    /// </summary>
    public async Task<JobTestResult> TestAsync(QdPrincipal caller, string idOrName, JsonNode? paramValues = null, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Manage);
        var (view, _) = await FindAsync(idOrName, ct);
        var definition = view.Definition;
        var deps = new RuntimeJobDeps { Executor = _options.Deps.Executor, Flows = _options.Deps.Flows, Notifications = () => null, HttpAllowedHosts = _options.Deps.HttpAllowedHosts, Http = _options.Deps.Http };
        var job = new RuntimeJob((JsonObject)definition.DeepClone(), view.DefinitionVersion, deps, view.Id, view.Origin);
        var values = CheckParams(definition, paramValues);
        var logger = new QdJobLogger();
        var context = new QdJobExecutionContext(logger, EmptyServices.Instance, Guid.NewGuid().ToString(), 0);
        var timeoutText = Text(definition["timeout"]) is { Length: > 0 } t ? t : JobDefinitionModel.DefaultTimeout;
        var limit = TimeSpan.FromMilliseconds(JobDefinitionModel.ParseIntervalMs(timeoutText) ?? 300_000);
        using var timeout = new CancellationTokenSource(limit, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var started = _time.GetTimestamp();
        var status = "completed";
        string? error = null;
        try
        {
            await job.RunAsync(context, values, linked.Token);
            if (linked.IsCancellationRequested) status = timeout.IsCancellationRequested ? "timed_out" : "cancelled";
        }
        catch (Exception ex)
        {
            if (linked.IsCancellationRequested) status = timeout.IsCancellationRequested ? "timed_out" : "cancelled";
            else
            {
                status = "failed";
                error = ex.Message;
            }
        }
        if (status == "timed_out") error = $"the run exceeded its time limit ({timeoutText})";
        var duration = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        await AuditAsync("jobs.definition.test", caller, view.Name, $"Test run of job {view.Name}: {status}", new() { ["status"] = status, ["duration"] = duration }, ct);
        return new JobTestResult(status, duration, error, [.. logger.Entries.Select(l => (Iso(new DateTimeOffset(DateTime.SpecifyKind(l.Timestamp, DateTimeKind.Utc))), l.Level, l.Message))]);
    }

    // ------------------------------------------------------------------ YAML

    private JobYamlResult ReadText(JsonNode? yaml, bool defer = false)
    {
        if (!FlowExpression.IsString(yaml, out var text)) throw JobDefinitionException.InvalidField("yaml", "yaml must be text");
        return JobYaml.Read(text, Context(defer));
    }

    /// <summary>The reader's result for a text: the jobs it gives and the problems with line and column. Writes nothing.</summary>
    public JsonObject YamlCheck(QdPrincipal caller, JsonNode? yaml)
    {
        Require(caller, JobsPermissions.Read);
        var read = ReadText(yaml);
        return new JsonObject
        {
            ["jobs"] = new JsonArray([.. read.Jobs.Select(j => (JsonNode?)new JsonObject
            {
                ["name"] = j.Name, ["definition"] = j.Definition.DeepClone(), ["line"] = j.Line,
                ["issues"] = new JsonArray([.. j.Issues.Select(i => (JsonNode?)JobDefinitionException.IssueJson(i))]),
            })]),
            ["errors"] = new JsonArray([.. read.Errors.Select(e => (JsonNode?)JobDefinitionException.ProblemJson(e))]),
        };
    }

    /// <summary>The reader's result with its typed jobs and errors (for the commands and tools that act on it).</summary>
    public JobYamlResult YamlRead(QdPrincipal caller, JsonNode? yaml)
    {
        Require(caller, JobsPermissions.Read);
        return ReadText(yaml);
    }

    /// <summary>YAML text of stored jobs (<paramref name="ids"/>, by id or name) or of one definition in the body.</summary>
    public async Task<string> ToYamlAsync(QdPrincipal caller, JsonNode? ids, JsonNode? definition, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Read);
        if (ids != null)
        {
            if (ids is not JsonArray { Count: > 0 } list || list.Any(i => !FlowExpression.IsString(i, out _)))
                throw JobDefinitionException.InvalidField("ids", "ids must be a list of job ids or names");
            var definitions = new List<JsonObject>();
            foreach (var id in list) definitions.Add((await FindAsync(Text(id), ct)).View.Definition);
            return JobYaml.Write(definitions);
        }
        return JobYaml.Write([DefinitionOf(definition)]);
    }

    /// <summary>Imports every job of a text, or none: all are read and checked first; an existing runtime job needs <c>overwrite</c>.</summary>
    public async Task<JsonObject> ImportYamlAsync(QdPrincipal caller, JsonNode? yaml, JsonNode? overwriteNode, CancellationToken ct = default)
    {
        Require(caller, JobsPermissions.Edit);
        var overwrite = false;
        if (overwriteNode != null)
        {
            if (!FlowExpression.IsBool(overwriteNode, out overwrite)) throw JobDefinitionException.InvalidField("overwrite", "overwrite must be true or false");
        }
        if (FlowExpression.IsString(yaml, out var text) && Encoding.UTF8.GetByteCount(text) > MaxYamlBytes) throw new JobDefinitionException(413, "too_large", $"a text is at most {MaxYamlBytes / 1024} KB");
        var read = ReadText(yaml);
        if (read.Errors.FirstOrDefault(e => e.Code == "flows_required") is { } needed) throw JobDefinitionException.FlowsRequired(needed.Message);
        if (read.Errors.Count > 0) throw JobDefinitionException.InvalidYaml(read.Errors);
        if (read.Jobs.Count == 0) throw JobDefinitionException.InvalidField("yaml", "the text holds no job");
        var existing = new Dictionary<string, JobDefinitionRecord>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in read.Jobs)
        {
            if (!seen.Add(job.Name)) throw JobDefinitionException.NameTaken(job.Name);
            await CheckEscalationAsync(caller, job.Definition, ct);
            lock (_lock)
                if (_runtimes.TryGetValue(job.Name, out var taken) && taken.Origin == JobOrigins.File) throw JobDefinitionException.CodeJob();
            var found = await _store.GetAsync(job.Name, ct);
            if (found == null) continue;
            if (!overwrite) throw JobDefinitionException.NameTaken(job.Name);
            existing[job.Name] = found;
        }
        var output = new JsonArray();
        foreach (var job in read.Jobs)
        {
            existing.TryGetValue(job.Name, out var before);
            var saved = await SaveAsync(caller, job.Definition, before, "Imported from YAML", ct);
            await AuditAsync("jobs.definition.import", caller, saved.Name, $"{(before != null ? "Replaced" : "Imported")} job {saved.Name} from YAML", new() { ["overwrite"] = before != null }, ct);
            await PublishAsync(before != null ? "job:updated" : "job:created", new() { ["jobId"] = JobDefinitionModel.JobIdOf(saved.Name), ["name"] = saved.Name, ["kind"] = JobDefinitionModel.KindOf(saved.Definition) }, ct);
            output.Add(ViewOf(saved).ToJson());
        }
        return new JsonObject { ["definitions"] = output };
    }

    // ------------------------------------------------------------------ schema

    /// <summary>The kinds a job may run on this server (<c>GET /schema</c>'s <c>kinds</c>).</summary>
    public List<JobKindInfo> Kinds()
    {
        var host = _options.Deps.Flows();
        return JobKinds.Of(host != null, host?.Catalog());
    }

    public JsonObject Schema(QdPrincipal caller)
    {
        Require(caller, JobsPermissions.Read);
        var kinds = Kinds();
        var schema = JobKinds.YamlSchema(kinds);
        schema["kinds"] = new JsonArray([.. kinds.Select(k => (JsonNode?)k.ToJson())]);
        return schema;
    }

    // ------------------------------------------------------------------ files

    /// <summary>Whether a runtime job from the Console has this name (a file may not take it).</summary>
    public async Task<bool> HasUiJobAsync(string name, CancellationToken ct = default) => await _store.GetAsync(name, ct) != null;

    /// <summary>Context for validating a file job: what needs the flows plugin is not reported while it has not mounted.</summary>
    public RunKindContext FileContext() => Context(true);

    /// <summary>Creates or replaces the job of a file (trusted: no escalation check).</summary>
    public void ApplyFileJob(JsonObject definition, string sourceId, string detail) => Register(definition, JobOrigins.File, 1, null, (sourceId, detail));

    /// <summary>A file that is gone: the job is unregistered, its history stays.</summary>
    public void RemoveFileJob(string name)
    {
        bool file;
        lock (_lock) file = _runtimes.TryGetValue(name, out var r) && r.Origin == JobOrigins.File;
        if (file) Unregister(name);
    }
}
