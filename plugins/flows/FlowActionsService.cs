using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Expressions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>A custom action as the API answers it.</summary>
public sealed record FlowActionView
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public string Title { get; init; } = "";
    public string Group { get; init; } = "";

    /// <summary><c>ui</c> (stored) or <c>code</c> (<c>AddAction</c>: read-only).</summary>
    public string Origin { get; init; } = "ui";

    public int Revision { get; init; } = 1;
    public JsonObject Definition { get; init; } = new();

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CreatedAt { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdatedAt { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdatedBy { get; init; }

    public IReadOnlyList<FlowIssue> Issues { get; init; } = [];
}

/// <summary>The body of <c>POST /actions</c>, <c>PUT /actions/{id}</c> and <c>POST /actions/validate</c>.</summary>
public sealed record FlowActionRequest
{
    public JsonNode? Definition { get; init; }
    public JsonNode? ExpectedRevision { get; init; }
}

/// <summary>The answer of <c>POST /actions/{id}/test</c>.</summary>
public sealed record FlowActionTestResult(string Status, JsonNode? Output, JsonObject? Error, long DurationMs)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["status"] = Status };
        if (Output != null || Status == "completed") o["output"] = Output?.DeepClone();
        if (Error != null) o["error"] = Error.DeepClone();
        o["durationMs"] = DurationMs;
        return o;
    }
}

/// <summary>What <see cref="FlowActionsService"/> needs.</summary>
public sealed class FlowActionsServiceOptions
{
    public required IFlowsStore Store { get; init; }
    public required FlowStepRegistry Registry { get; init; }
    public required IQdEventBus EventBus { get; init; }
    public required FlowActionStepDeps Steps { get; init; }
    public Func<AuditEntry, CancellationToken, Task>? Audit { get; init; }
    public FlowSecretResolver? Secrets { get; init; }
    public ILogger? Logger { get; init; }
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Called after the registry changed (the compiled graphs hold the old settings of a type).</summary>
    public Action? OnChanged { get; init; }

    /// <summary>Whether the saver may start a flow by hand (the flows service's <c>MayRunAsync</c>; null: no such flow). An action of kind flow is checked when it is saved.</summary>
    public Func<QdPrincipal, string, CancellationToken, Task<bool?>>? MayRun { get; init; }
}

/// <summary>
/// Custom actions (contract section 7a): stored definitions that become the step types <c>custom.&lt;name&gt;</c>. The registry holds them; a change registers or
/// removes the type at once, another instance's change is found by a cheap stamp every 30 seconds.
/// </summary>
public sealed class FlowActionsService : IAsyncDisposable
{
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

    private readonly FlowActionsServiceOptions _options;
    private readonly IFlowsStore _store;
    private readonly FlowStepRegistry _registry;
    private readonly IQdEventBus _bus;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, JsonObject> _code = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _loaded = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sync = new(1, 1);
    private FlowChangeStamp? _stamp;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public FlowActionsService(FlowActionsServiceOptions options)
    {
        _options = options;
        _store = options.Store;
        _registry = options.Registry;
        _bus = options.EventBus.ForSource(FlowsEvents.Source);
        _time = options.TimeProvider ?? TimeProvider.System;
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Actions written in code (<c>AddAction</c>): validated now (a bad one throws), registered by <see cref="StartAsync"/>.</summary>
    public void AddCode(JsonNode? definition)
    {
        var issues = FlowActionModel.Validate(definition);
        if (issues.Count > 0)
            throw new InvalidOperationException($"flows: the action {(definition is JsonObject o && o["name"] != null ? FlowExpression.ToText(o["name"]) : "?")} is not valid: {(issues[0].Field is { Length: > 0 } f ? $"{f}: " : "")}{issues[0].Message}");
        var def = FlowActionModel.Canonicalize(FlowActionModel.Normalize((JsonObject)definition!));
        var name = FlowExpression.ToText(def["name"]);
        if (!_code.TryAdd(name, def)) throw new InvalidOperationException($"flows: the action {name} is added twice");
    }

    /// <summary>Registers the code actions and those of the store; with a <paramref name="refresh"/> (0: none) looks for another instance's change that often.</summary>
    public async Task StartAsync(TimeSpan? refresh = null, CancellationToken ct = default)
    {
        foreach (var def in _code.Values) _registry.Register(FlowActionStep.Create(def, _options.Steps), "custom");
        await ReloadAsync(ct);
        // A custom action changed on another copy: read the actions again now, the periodic check stays as the safety net (contract 35.7)
        _changed ??= _bus.Subscribe(ActionsChangedEvent, async (_, _) =>
        {
            try
            {
                await RefreshAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _options.Logger?.LogWarning("flows: refreshing actions: {Message}", ex.Message);
            }
        }, new QdEventSubscribeOptions { Title = "Reloads the custom actions", System = true });
        var every = refresh ?? RefreshEvery;
        if (every > TimeSpan.Zero && _loop == null)
        {
            _stop = new CancellationTokenSource();
            _loop = Task.Run(() => LoopAsync(every, _stop.Token));
        }
    }

    private async Task LoopAsync(TimeSpan every, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await RefreshAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Logger?.LogWarning("flows: refreshing actions: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _changed?.Dispose();
        _changed = null;
        var stop = _stop;
        _stop = null;
        if (stop != null) await stop.CancelAsync();
        if (_loop != null) await _loop;
        _loop = null;
        stop?.Dispose();
    }

    /// <summary>Looks at the stamp (one statement) and reloads the actions only when it moved.</summary>
    public async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        var stamp = await _store.ActionStampAsync(ct);
        if (_stamp != null && stamp == _stamp) return false;
        await ReloadAsync(ct);
        return true;
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var stamp = await _store.ActionStampAsync(ct);
            var all = await _store.AllActionsAsync(ct);
            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in all)
            {
                present.Add(record.Name);
                if (_code.ContainsKey(record.Name)) continue;
                if (_loaded.TryGetValue(record.Name, out var revision) && revision == record.Revision && _registry.Has(FlowActionModel.TypeOf(record.Name))) continue;
                RegisterRecord(record);
            }
            foreach (var name in _loaded.Keys.ToList())
            {
                if (present.Contains(name)) continue;
                _loaded.Remove(name);
                _registry.Unregister(FlowActionModel.TypeOf(name));
            }
            _stamp = stamp;
            _options.OnChanged?.Invoke();
        }
        finally
        {
            _sync.Release();
        }
    }

    private void RegisterRecord(FlowActionRecord record)
    {
        var issues = FlowActionModel.Validate(record.Definition);
        if (issues.Count > 0)
        {
            _options.Logger?.LogWarning("flows: the stored action {Name} is not valid and is left out: {Message}", record.Name, issues[0].Message);
            _registry.Unregister(FlowActionModel.TypeOf(record.Name));
            _loaded[record.Name] = record.Revision;
            return;
        }
        _registry.Register(FlowActionStep.Create(record.Definition, _options.Steps), "custom");
        _loaded[record.Name] = record.Revision;
        _options.OnChanged?.Invoke();
    }

    // ------------------------------------------------------------------ helpers

    private string Now() => FlowTime.Iso(_time.GetUtcNow());

    private static void Require(QdPrincipal caller, string permission)
    {
        if (!caller.Can(permission)) throw FlowsException.Forbidden(permission);
    }

    private static string Actor(QdPrincipal caller) => caller.UserName;

    private async Task AuditAsync(string evt, QdPrincipal caller, string target, string details, Dictionary<string, object?>? properties, CancellationToken ct)
    {
        if (_options.Audit == null) return;
        try
        {
            var name = Actor(caller);
            await _options.Audit(new AuditEntry
            {
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(), Event = evt, Username = name, UserId = caller.UserId, Actor = name, ActorId = caller.UserId,
                Target = target, Details = details, Properties = properties,
            }, ct);
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: audit failed: {Message}", ex.Message);
        }
    }

    private async Task EmitAsync(string type, Dictionary<string, object?> data, CancellationToken ct)
    {
        await _bus.PublishAsync(type, data, QdEventAudience.WithPermission(FlowsPermissions.Read), ct);
        if (!type.StartsWith("flow:action-", StringComparison.Ordinal)) return;
        try
        {
            // Every copy reads the actions again at once (contract 35.7); a failed publish leaves it to the 30 second check
            await _bus.PublishAsync(ActionsChangedEvent, new Dictionary<string, object?> { ["name"] = data.GetValueOrDefault("name") }, new QdEventAudience(Internal: true), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Logger?.LogWarning("flows: announcing the action change failed: {Message}", ex.Message);
        }
    }

    /// <summary>The internal event every copy reads the actions again on (contract 35.7).</summary>
    public const string ActionsChangedEvent = "flows:actions-changed";

    private IDisposable? _changed;

    private static FlowActionView CodeView(JsonObject def)
    {
        var name = FlowExpression.ToText(def["name"]);
        return new FlowActionView
        {
            Id = $"code:{name}", Name = name, Type = FlowActionModel.TypeOf(name), Title = FlowActionModel.Title(def, name), Group = FlowActionModel.Group(def), Origin = "code",
            Revision = 1, Definition = (JsonObject)def.DeepClone(),
        };
    }

    private static FlowActionView StoredView(FlowActionRecord r) => new()
    {
        Id = r.Id, Name = r.Name, Type = FlowActionModel.TypeOf(r.Name), Title = r.Title, Group = r.Group, Origin = "ui", Revision = r.Revision, Definition = (JsonObject)r.Definition.DeepClone(),
        CreatedAt = r.CreatedAt, UpdatedAt = r.UpdatedAt, UpdatedBy = r.UpdatedBy,
    };

    private async Task<(FlowActionView View, FlowActionRecord? Record)> FindAsync(string idOrName, CancellationToken ct)
    {
        var bare = idOrName.StartsWith("code:", StringComparison.Ordinal) ? idOrName["code:".Length..] : idOrName;
        if (_code.TryGetValue(bare, out var code)) return (CodeView(code), null);
        var record = await _store.GetActionAsync(idOrName, ct) ?? throw FlowsException.NotFound("action");
        return (StoredView(record), record);
    }

    private static JsonObject DefinitionOf(JsonNode? body)
    {
        var raw = (body as JsonObject)?["definition"];
        if (raw is not JsonObject) throw FlowsException.InvalidField("definition", "definition must be an object");
        var issues = FlowActionModel.Validate(raw);
        if (issues.Count > 0) throw FlowsException.InvalidDefinition(issues);
        return FlowActionModel.Canonicalize((JsonObject)raw);
    }

    // ------------------------------------------------------------------ API

    public async Task<FlowPage<FlowActionView>> ListAsync(QdPrincipal caller, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        query ??= new FlowQuery();
        var paging = FlowsService.Paging(query);
        var q = query.Q?.Trim().ToLowerInvariant() ?? "";
        var fromCode = _code.Values
            .Where(d => q.Length == 0 || FlowExpression.ToText(d["name"]).Contains(q, StringComparison.Ordinal) || FlowActionModel.Title(d, "").ToLowerInvariant().Contains(q, StringComparison.Ordinal))
            .Select(CodeView);
        // Code actions first (they are few), then the stored ones, paged as one list ordered by name
        var stored = await _store.ListActionsAsync(q.Length == 0 ? null : q, FlowPageRequest.All, ct);
        var all = fromCode.Concat(stored.Items.Where(r => !_code.ContainsKey(r.Name)).Select(StoredView)).OrderBy(a => a.Name, StringComparer.Ordinal).ToList();
        return new FlowPage<FlowActionView>([.. all.Skip(paging.Skip).Take(paging.Size)], all.Count);
    }

    public async Task<FlowActionView> GetAsync(QdPrincipal caller, string idOrName, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        return (await FindAsync(idOrName, ct)).View;
    }

    public Task<IReadOnlyList<FlowIssue>> ValidateAsync(QdPrincipal caller, FlowActionRequest body)
    {
        Require(caller, FlowsPermissions.Read);
        return Task.FromResult<IReadOnlyList<FlowIssue>>(FlowActionModel.Validate(body.Definition));
    }

    /// <summary>Whoever saves an action holds every permission it lists: editing an action never does more than its editor may.</summary>
    private static void CheckPermissions(QdPrincipal caller, JsonObject def)
    {
        var lacking = FlowActionModel.PermissionsOf(def).Where(p => !QdPermissionMatcher.HasPermission(caller.Permissions, p)).ToList();
        if (lacking.Count > 0) throw FlowsException.PermissionEscalation(lacking);
    }

    /// <summary>An action of kind flow starts its flow as the flow's caller: the saver must be allowed to start it themselves.</summary>
    private async Task CheckRunnerAsync(QdPrincipal caller, JsonObject def, CancellationToken ct)
    {
        var run = def["run"] as JsonObject;
        if (FlowExpression.ToText(run?["type"]) != "flow" || !FlowExpression.IsString(run?["flow"], out var flow) || flow.Length == 0 || flow.Contains("{{", StringComparison.Ordinal)) return;
        if (_options.MayRun != null && await _options.MayRun(caller, flow, ct) == false) throw FlowsException.RunnerEscalation(flow);
    }

    /// <summary>What a save checks of the definition itself: the saver holds every permission it lists, and may start the flow of an action of kind flow.</summary>
    private async Task CheckDefinitionAsync(QdPrincipal caller, JsonObject def, CancellationToken ct)
    {
        CheckPermissions(caller, def);
        await CheckRunnerAsync(caller, def, ct);
    }

    /// <summary>
    /// What a save of this action checks before it writes (the permission, the definition, the permissions to hold, the runner of a flow action, a code action):
    /// the definition as it would be saved, and the stored action of that name (null for a new one). Writes nothing.
    /// </summary>
    public async Task<(JsonObject Definition, FlowActionView? Current)> CheckSaveAsync(QdPrincipal caller, FlowActionRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var def = DefinitionOf(new JsonObject { ["definition"] = body.Definition?.DeepClone() });
        await CheckDefinitionAsync(caller, def, ct);
        var name = FlowExpression.ToText(def["name"]);
        if (_code.ContainsKey(name)) throw FlowsException.CodeAction();
        FlowActionView? current = null;
        try
        {
            current = (await FindAsync(name, ct)).View;
        }
        catch (FlowsException ex) when (ex.Code == "not_found")
        {
        }
        return (def, current);
    }

    public async Task<FlowActionView> CreateAsync(QdPrincipal caller, FlowActionRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var def = DefinitionOf(new JsonObject { ["definition"] = body.Definition?.DeepClone() });
        await CheckDefinitionAsync(caller, def, ct);
        var name = FlowExpression.ToText(def["name"]);
        if (_code.ContainsKey(name)) throw FlowsException.ActionNameTaken(name);
        var now = Now();
        var record = new FlowActionRecord
        {
            Id = Guid.NewGuid().ToString(), Name = name, Title = FlowActionModel.Title(def, name), Group = FlowActionModel.Group(def), Definition = def, Revision = 1,
            CreatedAt = now, CreatedBy = Actor(caller), UpdatedAt = now, UpdatedBy = Actor(caller),
        };
        try
        {
            await _store.InsertActionAsync(record, ct);
        }
        catch (FlowNameTakenException)
        {
            throw FlowsException.ActionNameTaken(name);
        }
        await _sync.WaitAsync(ct);
        try
        {
            RegisterRecord(record);
            _stamp = await _store.ActionStampAsync(ct);
        }
        finally
        {
            _sync.Release();
        }
        await AuditAsync("flows.action.create", caller, $"action:{name}", $"Created the custom action {name}", new() { ["name"] = name }, ct);
        await EmitAsync("flow:action-created", new() { ["name"] = name, ["type"] = FlowActionModel.TypeOf(name) }, ct);
        return StoredView(record);
    }

    public async Task<FlowActionView> UpdateAsync(QdPrincipal caller, string idOrName, FlowActionRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var (current, stored) = await FindAsync(idOrName, ct);
        if (stored == null) throw FlowsException.CodeAction();
        if (!(FlowExpression.IsNumber(body.ExpectedRevision, out var expectedValue) && expectedValue == Math.Floor(expectedValue) && expectedValue >= 1 && expectedValue <= int.MaxValue))
            throw FlowsException.InvalidField("expectedRevision", "expectedRevision must be the revision you loaded");
        var expected = (int)expectedValue;
        var def = DefinitionOf(new JsonObject { ["definition"] = body.Definition?.DeepClone() });
        var name = FlowExpression.ToText(def["name"]);
        if (name != current.Name) throw FlowsException.InvalidField("name", "the name of an action cannot change");
        await CheckDefinitionAsync(caller, def, ct);
        var record = stored with { Title = FlowActionModel.Title(def, name), Group = FlowActionModel.Group(def), Definition = def, UpdatedAt = Now(), UpdatedBy = Actor(caller) };
        if (!await _store.UpdateActionAsync(record, expected, ct))
        {
            var latest = await _store.GetActionAsync(stored.Id, ct) ?? throw FlowsException.NotFound("action");
            throw FlowsException.ActionConflict(latest.Revision);
        }
        var saved = record with { Revision = expected + 1 };
        await _sync.WaitAsync(ct);
        try
        {
            RegisterRecord(saved);
            _stamp = await _store.ActionStampAsync(ct);
        }
        finally
        {
            _sync.Release();
        }
        await AuditAsync("flows.action.update", caller, $"action:{name}", $"Updated the custom action {name}", new() { ["name"] = name, ["revision"] = saved.Revision }, ct);
        await EmitAsync("flow:action-updated", new() { ["name"] = name, ["type"] = FlowActionModel.TypeOf(name), ["revision"] = saved.Revision }, ct);
        return StoredView(saved);
    }

    public async Task RemoveAsync(QdPrincipal caller, string idOrName, bool force = false, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var (current, stored) = await FindAsync(idOrName, ct);
        if (stored == null) throw FlowsException.CodeAction();
        var users = await UsedByAsync(FlowActionModel.TypeOf(current.Name), ct);
        if (users.Count > 0 && !force) throw FlowsException.InUse(users);
        await _store.DeleteActionAsync(stored.Id, ct);
        await _sync.WaitAsync(ct);
        try
        {
            _loaded.Remove(current.Name);
            _registry.Unregister(FlowActionModel.TypeOf(current.Name));
            _options.OnChanged?.Invoke();
            _stamp = await _store.ActionStampAsync(ct);
        }
        finally
        {
            _sync.Release();
        }
        await AuditAsync("flows.action.delete", caller, $"action:{current.Name}", $"Deleted the custom action {current.Name}{(users.Count > 0 ? $" (used by {string.Join(", ", users)})" : "")}",
            new() { ["name"] = current.Name, ["force"] = force, ["usedBy"] = users }, ct);
        await EmitAsync("flow:action-deleted", new() { ["name"] = current.Name, ["type"] = FlowActionModel.TypeOf(current.Name) }, ct);
    }

    /// <summary>The names of the flows whose draft or a published version uses the step type.</summary>
    public async Task<IReadOnlyList<string>> UsedByAsync(string type, CancellationToken ct = default)
    {
        static bool Uses(JsonObject definition, string type) => (definition["nodes"] as JsonArray)?.OfType<JsonObject>().Any(n => FlowModel.Text(n, "type") == type) == true;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        for (var page = 1; ; page++)
        {
            var flows = await _store.ListFlowsAsync(new FlowListQuery { Paging = new FlowPageRequest(page, 100) }, ct);
            foreach (var row in flows.Items)
            {
                var flow = await _store.GetFlowAsync(row.Id, ct);
                if (flow == null) continue;
                if (Uses(flow.Draft, type)) names.Add(flow.Name);
                var versions = await _store.ListVersionsAsync(flow.Id, new FlowPageRequest(1, 1000), ct);
                foreach (var v in versions.Items)
                    if (await _store.GetVersionAsync(flow.Id, v.Version, ct) is { } full && Uses(full.Definition, type)) names.Add(flow.Name);
            }
            if ((long)page * 100 >= flows.Total) break;
        }
        return [.. names];
    }

    /// <summary>
    /// Runs the action once as the caller (not stored): needs <c>flows:run</c> and the permissions of the action's kind (403 <c>permission_denied</c> before running).
    /// A problem with the input is <c>status: failed</c> with <c>config_error</c>.
    /// </summary>
    public async Task<FlowActionTestResult> TestAsync(QdPrincipal caller, string idOrName, JsonNode? input, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Run);
        var (found, _) = await FindAsync(idOrName, ct);
        foreach (var permission in FlowActionModel.RequiredPermissions(found.Definition)) Require(caller, permission);
        // An action of kind flow starts its flow: the tester must be allowed to start it as a manual start would
        if (found.Definition["run"] is JsonObject target && FlowExpression.ToText(target["type"]) == "flow" && FlowExpression.IsString(target["flow"], out var targetFlow)
            && targetFlow.Length > 0 && !targetFlow.Contains("{{", StringComparison.Ordinal) && _options.MayRun != null && await _options.MayRun(caller, targetFlow, ct) == false)
            throw FlowsException.NotRunner();
        var values = input as JsonObject ?? new JsonObject();
        var step = _registry.Get(FlowActionModel.TypeOf(found.Name));
        if (step?.Execute == null) throw FlowsException.NotFound("action");
        var started = _time.GetTimestamp();
        long Elapsed() => (long)_time.GetElapsedTime(started).TotalMilliseconds;
        var masker = new SecretMasker();
        var problems = FlowConfigCheck.CheckRendered(step.ConfigSchema, values).Where(i => i.Severity == "error").ToList();
        if (problems.Count > 0) return new FlowActionTestResult("failed", null, new JsonObject { ["code"] = "config_error", ["message"] = problems[0].Message }, Elapsed());
        using var timeout = new CancellationTokenSource(TestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var name = Actor(caller);
        var flow = new FlowRef("test", $"test:{found.Name}", 0);
        var context = new FlowStepContext
        {
            Config = (JsonObject)values.DeepClone(),
            Context = new FlowContext { Trigger = null, Run = new FlowRunRef($"test:{found.Name}", Guid.NewGuid().ToString()), Flow = flow },
            IdempotencyKey = $"test:{found.Name}:{Guid.NewGuid()}",
            TimeoutMs = (int)TestTimeout.TotalMilliseconds,
            Caller = new QdPrincipal(caller.UserId ?? name, name, [.. caller.Permissions]),
            Now = () => _time.GetUtcNow(),
            Flow = flow,
            RunId = $"test:{found.Name}",
            NodeId = "test",
            Secrets = masker.Reader(_options.Secrets),
        };
        FlowActionTestResult result;
        try
        {
            var done = await step.Execute(context, linked.Token);
            result = new FlowActionTestResult("completed", masker.Value(done is FlowStepNext next ? next.Output : null), null, 0);
        }
        catch (FlowStepException ex)
        {
            var error = new JsonObject { ["code"] = ex.Code, ["message"] = masker.Text(ex.Message) };
            if (ex.Output != null) error["output"] = masker.Value(ex.Output);
            result = new FlowActionTestResult("failed", null, error, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            result = new FlowActionTestResult("failed", null, new JsonObject { ["code"] = "step_error", ["message"] = masker.Text(ex.Message) }, 0);
        }
        result = result with { DurationMs = Elapsed() };
        await AuditAsync("flows.action.test", caller, $"action:{found.Name}", $"Tested the custom action {found.Name}: {result.Status}", new() { ["name"] = found.Name, ["status"] = result.Status }, ct);
        return result;
    }
}

/// <summary>The flows service as the <c>flow</c> kind of a custom action uses it: it starts as the flow's identity, and follows and cancels as the system.</summary>
internal sealed class FlowActionFlows(FlowsService flows) : IFlowActionFlows
{
    public Task<string> StartAsync(string flow, JsonObject input, QdPrincipal caller, CancellationToken ct, bool openRunnersOnly = false) =>
        flows.StartRunAsync(flow, new FlowRunRequest { Input = input.DeepClone() }, caller, checkedAtSave: true, ct: ct, openRunnersOnly: openRunnersOnly);

    public async Task<FlowActionRunOutcome> WaitAsync(string runId, CancellationToken ct)
    {
        var run = await flows.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Poll = TimeSpan.FromMilliseconds(100) }, ct);
        return new FlowActionRunOutcome(run.Status, run.Output, run.Error?["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null);
    }

    public Task CancelAsync(string runId) => flows.CancelAsync(FlowsService.SystemCaller, runId);
}

/// <summary>Starts the custom actions when the host starts (before the definition sources load: a flow in a file may use one) and stops their refresh.</summary>
internal sealed class FlowActionsHost(FlowActionsService actions, TimeSpan? refresh) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => actions.StartAsync(refresh, cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken) => await actions.DisposeAsync();
}
