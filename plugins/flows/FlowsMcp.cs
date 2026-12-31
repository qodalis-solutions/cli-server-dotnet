using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Expressions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Flows.Yaml;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The flows MCP tools, with the permissions of the API: the reads need <c>flows:read</c>, <c>flows_save_draft</c> <c>flows:edit</c>,
/// <c>flows_publish</c> and <c>flows_set_enabled</c> <c>flows:publish</c>, <c>flows_run</c>, <c>flows_run_retry</c> and <c>flows_run_cancel</c>
/// <c>flows:run</c>. There is no delete tool. Every call goes through <see cref="FlowsService"/> as the caller: its permissions and audit apply.
/// </summary>
public sealed class FlowsMcpToolProvider(IServiceProvider services) : IMcpToolProvider
{
    // Resolved when a tool is listed or called: the providers are built with the container the service's own dependencies come from
    private FlowsService flows => services.GetRequiredService<FlowsService>();
    private FlowActionsService actions => services.GetRequiredService<FlowActionsService>();
    private FlowTasksService tasks => services.GetRequiredService<FlowTasksService>();

    /// <summary>The longest <c>flows_run</c> waits for the run to finish (an MCP call should not hang).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    public string? Feature => "flows";

    private static JsonObject Structured(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), FlowsJsonAttribute.Options);
        return node as JsonObject ?? new JsonObject { ["items"] = node };
    }

    private static McpToolResult Result(object value, string? text = null)
    {
        var structured = Structured(value);
        return McpToolResult.Ok(text ?? structured.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), structured);
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, QdPrincipal, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, context.Principal ?? FlowsService.SystemCaller, ct);
            }
            catch (FlowsException ex)
            {
                var body = ex.ToBody();
                return new McpToolResult { Text = body.ToJsonString(), Structured = body, IsError = true };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private static readonly JsonObject Paging = new()
    {
        ["page"] = McpSchema.Property("integer", "Page, from 1", JsonValue.Create(1)),
        ["size"] = McpSchema.Property("integer", "Rows per page (1-100)", JsonValue.Create(20)),
    };

    private static JsonObject Props(JsonObject first, JsonObject? more = null)
    {
        var all = new JsonObject();
        foreach (var (k, v) in first) all[k] = v!.DeepClone();
        if (more != null) foreach (var (k, v) in more) all[k] = v!.DeepClone();
        return all;
    }

    private static string? Whole(JsonObject args, string key) => McpSchema.GetInt64(args, key)?.ToString();

    private static JsonNode? Take(JsonObject args, string key) => args[key]?.DeepClone();

    private static string NameArg(JsonObject args) => McpSchema.GetString(args, "name") ?? "";

    // -- previews: what a change would do as output blocks, with the checks the call runs; nothing is saved -------------------------------------------------

    private static CalloutOutput Callout(string tone, string value, string? title = null) => new() { Tone = tone, Value = value, Title = title };

    private static string IssueLine(FlowIssue i) => $"{(i.NodeId != null ? i.NodeId + ": " : "")}{(i.Field != null ? i.Field + ": " : "")}{i.Message} ({i.Code})";

    /// <summary>The check of a definition as one callout: its errors, else its warnings, else that it is valid.</summary>
    private static CalloutOutput CheckCallout(IEnumerable<FlowIssue> issues, string subject)
    {
        var all = issues.ToList();
        var errors = all.Where(i => i.Severity == "error").ToList();
        var warnings = all.Where(i => i.Severity != "error").ToList();
        if (errors.Count > 0) return Callout("danger", string.Join('\n', errors.Select(IssueLine)), $"{subject} has {errors.Count} problem(s)");
        if (warnings.Count > 0) return Callout("warning", string.Join('\n', warnings.Select(IssueLine)), $"{subject} is valid, with warnings");
        return Callout("success", $"{subject} is valid");
    }

    /// <summary>The message of a refused check as an error callout (with the line and column of each YAML error).</summary>
    private static List<CliServerOutput> Failure(Exception ex)
    {
        if (ex is FlowsException flows)
        {
            var body = flows.ToBody();
            var errors = (body["errors"] ?? body["issues"]) as JsonArray;
            var detail = errors is { Count: > 0 }
                ? "\n" + string.Join('\n', errors.OfType<JsonObject>().Select(e =>
                    $"{(e["line"] != null ? $"{e["line"]}:{e["column"] ?? 1} " : "")}{e["message"]?.GetValue<string>() ?? e["code"]?.GetValue<string>()}"))
                : "";
            return [Callout("danger", flows.Message + detail)];
        }
        return [Callout("danger", ex.Message)];
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>> Previewed(Func<JsonObject, QdPrincipal, CancellationToken, Task<List<CliServerOutput>>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return new QdToolPreview(await fn(args, context.Principal ?? FlowsService.SystemCaller, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new QdToolPreview(Failure(ex));
            }
        };

    /// <summary>A flow as the YAML the diffs compare: the same rendering on both sides, so only real changes show.</summary>
    private async Task<string> YamlOfAsync(QdPrincipal caller, string flowName, string? title, string? description, bool? enabled, JsonNode definition, CancellationToken ct) =>
        (await flows.ToYamlAsync(caller, new FlowYamlExportRequest
        {
            Name = JsonValue.Create(flowName), Title = title == null ? null : JsonValue.Create(title), Description = description == null ? null : JsonValue.Create(description),
            Enabled = enabled == null ? null : JsonValue.Create(enabled.Value), Definition = definition.DeepClone(),
        }, ct)).Yaml;

    /// <summary>The reading of <c>flows_save_draft</c>'s arguments, the call's and the preview's: the definition (from YAML or given), its title and description.</summary>
    private async Task<(string FlowName, JsonNode? Title, JsonNode? Description, JsonNode? Definition)> ReadDraftAsync(QdPrincipal caller, JsonObject args, CancellationToken ct)
    {
        var flowName = NameArg(args);
        var title = Take(args, "title");
        var description = Take(args, "description");
        var definition = Take(args, "definition");
        if (args["yaml"] != null)
        {
            if (definition != null) throw FlowsException.InvalidField("yaml", "give either yaml or definition");
            var read = await flows.YamlCheckAsync(caller, Take(args, "yaml"), new JsonObject { ["name"] = flowName, ["title"] = McpSchema.GetString(args, "title") }, ct);
            if (read.Errors.Count > 0) throw FlowsException.InvalidYaml([.. read.Errors.Select(e => (JsonNode?)JsonSerializer.SerializeToNode(e, FlowsJsonAttribute.Options))]);
            if (read.Flows.Count != 1) throw FlowsException.InvalidField("yaml", "the YAML must hold exactly one flow");
            var flow = read.Flows[0];
            if (flow.Name != flowName) throw FlowsException.InvalidField("yaml", $"the YAML names the flow {flow.Name}, not {flowName}");
            definition = flow.Definition.DeepClone();
            title ??= JsonValue.Create(flow.Title);
            description ??= flow.Description == null ? null : JsonValue.Create(flow.Description);
        }
        else if (definition == null) throw FlowsException.InvalidField("definition", "give a definition or yaml");
        return (flowName, title, description, definition);
    }

    private async Task<FlowView?> ExistsAsync(QdPrincipal caller, string flowName, CancellationToken ct)
    {
        try
        {
            return await flows.GetAsync(caller, flowName, ct);
        }
        catch (FlowsException ex) when (ex.Code == "not_found")
        {
            return null;
        }
    }

    private static JsonObject ActionDefinitionOf(JsonObject args) => (McpSchema.GetString(args, "yaml") is { } text ? FlowActionText.Parse(text) : Take(args, "definition")) as JsonObject
        ?? throw FlowsException.InvalidField("definition", "definition must be an object");

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var name = McpSchema.Property("string", "The flow name (or id)");
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "flows_list",
                Description = "Lists the flows (name, title, enabled, published version, trigger, last run), filtered by text or enabled state",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["q"] = McpSchema.Property("string", "Text in the name or title"), ["enabled"] = McpSchema.Property("boolean") }, Paging)),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var enabled = McpSchema.GetBoolean(args, "enabled");
                    return Result(await flows.ListAsync(caller, new FlowQuery
                    {
                        Q = McpSchema.GetString(args, "q"), Enabled = enabled == null ? null : enabled.Value ? "true" : "false", Page = Whole(args, "page"), Size = Whole(args, "size"),
                    }, ct));
                }),
            },
            new()
            {
                Name = "flows_get",
                Description = "One flow with its draft definition (nodes and edges), draft revision and the problems of the draft",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone() }, "name"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.GetAsync(caller, NameArg(args), ct))),
            },
            new()
            {
                Name = "flows_steps",
                Description = "The step catalog: every step type with its config schema (JSON Schema), ports, group, availability and the permissions it needs. Read it before writing a flow",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller, ct) => Task.FromResult(Result(flows.StepCatalog(caller)))),
            },
            new()
            {
                Name = "flows_sources",
                Description = "The flow definition sources (code, files, directory, package, other plugins): id, title, kind, mode (code or seed), number of flows, when loaded and the error of a failed load",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [FlowsPermissions.Admin],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller, ct) =>
                {
                    var sources = flows.ListSources(caller);
                    return Task.FromResult(Result(new { sources }, string.Join('\n', sources.Select(o => $"{o.Id} ({o.Kind}, {o.Mode}): {o.Flows} flow(s){(o.Error != null ? $" - ERROR {o.Error}" : "")}"))));
                }),
            },
            new()
            {
                Name = "flows_schema",
                Description = "The JSON Schema (draft 2020-12) of a flow written as YAML, built from the step types available now: the keys of a document, the settings of every step type, the wiring (next, then, else, cases, default, on_error). Read it before writing YAML",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller, ct) => Task.FromResult(Result(flows.YamlSchema(caller).Schema))),
            },
            new()
            {
                Name = "flows_check_yaml",
                Description = "Checks a flow written as YAML (or JSON) and returns { flows, errors }: every error has line, column, code and message. Nothing is saved. Write the YAML, check it here until errors is empty, then save it with flows_save_draft or flows_import",
                InputSchema = McpSchema.Object(new JsonObject { ["yaml"] = McpSchema.Property("string", "The flow as YAML") }, "yaml"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.YamlCheckAsync(caller, Take(args, "yaml"), null, ct))),
            },
            new()
            {
                Name = "flows_import",
                Description = "Creates flows from YAML text (the usual way to create a flow): imports them as drafts, all or none (a problem anywhere imports nothing and returns invalid_yaml with the errors). A flow with enabled: true is published and enabled. overwrite replaces the draft of an existing flow of the same name",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["yaml"] = McpSchema.Property("string", "The flows as YAML, documents separated by ---"),
                    ["overwrite"] = McpSchema.Property("boolean", "Replace the draft of a flow of the same name", JsonValue.Create(false)),
                }, "yaml"),
                RequiredPermissions = [FlowsPermissions.Edit],
                // Replacing the draft of a flow of the same name loses the old draft
                ClassifyAsync = (args, _, _) => Task.FromResult(args["overwrite"] is JsonValue v && v.TryGetValue<bool>(out var overwrite) && overwrite ? QdToolClass.Destructive : QdToolClass.Change),
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.ImportYamlAsync(caller, Take(args, "yaml"), Take(args, "overwrite"), ct))),
            },
            new()
            {
                Name = "flows_export",
                Description = "A flow as YAML text, the form to read, change and save back with flows_save_draft or flows_import",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone() }, "name"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var text = await flows.ToYamlAsync(caller, new FlowYamlExportRequest { Ids = new JsonArray(NameArg(args)) }, ct);
                    return Result(text, text.Yaml);
                }),
            },
            new()
            {
                Name = "flows_validate",
                Description = "Checks the draft of a flow, or a definition object given in `definition` (nothing is saved); returns { valid, issues } with code, field and message per problem",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone(), ["definition"] = McpSchema.Property("object", "A definition to check instead of the saved draft") }, "name"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.ValidateAsync(caller, NameArg(args), Take(args, "definition"), ct))),
            },
            new()
            {
                Name = "flows_save_draft",
                Description = "Creates a flow, or saves the draft of an existing one, from a definition object ({schema:1, nodes, edges}). Write the flow, validate it with flows_validate, save the draft, publish it with flows_publish, then run it with flows_run. For an existing flow pass expectedRevision (the draftRevision from flows_get)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["name"] = McpSchema.Property("string", "Lowercase letters, digits and dashes"), ["title"] = McpSchema.Property("string"), ["description"] = McpSchema.Property("string"),
                    ["definition"] = McpSchema.Property("object", "The flow definition: schema, nodes (id, type, config), edges (id, from, to, port)"),
                    ["yaml"] = McpSchema.Property("string", "The flow as YAML instead of definition (check it first with flows_check_yaml); its name and title are used when name and title are left out"),
                    ["expectedRevision"] = McpSchema.Property("integer", "The draftRevision you loaded; required to change an existing flow"),
                }, "name"),
                RequiredPermissions = [FlowsPermissions.Edit],
                PreviewAsync = Previewed(async (args, caller, ct) =>
                {
                    var next = await ReadDraftAsync(caller, args, ct);
                    var current = await ExistsAsync(caller, next.FlowName, ct);
                    // The checks of the save, the ones the call runs (permission, name, texts, secrets, code flow, revision)
                    if (current != null)
                    {
                        var checkedSave = await flows.CheckSaveDraftAsync(caller, next.FlowName,
                            new FlowSaveRequest { Title = next.Title, Description = next.Description, Definition = next.Definition, ExpectedRevision = Take(args, "expectedRevision") }, ct);
                        if (checkedSave.ExpectedRevision != current.DraftRevision) throw FlowsException.Conflict(current.DraftRevision);
                    }
                    else await flows.CheckCreateAsync(caller, new FlowCreateRequest { Name = JsonValue.Create(next.FlowName), Title = next.Title, Description = next.Description, Definition = next.Definition }, ct);
                    var title = FlowExpression.IsString(next.Title, out var t) ? t : current?.Title ?? next.FlowName;
                    var description = FlowExpression.IsString(next.Description, out var d) ? d : current?.Description;
                    // The YAML of the new draft is read back, so its check is the one the YAML check gives (and renders like the current draft)
                    var written = await YamlOfAsync(caller, next.FlowName, title, description, current?.Enabled, next.Definition!, ct);
                    var check = await flows.YamlCheckAsync(caller, JsonValue.Create(written), null, ct);
                    if (check.Errors.Count > 0) throw FlowsException.InvalidYaml([.. check.Errors.Select(e => (JsonNode?)JsonSerializer.SerializeToNode(e, FlowsJsonAttribute.Options))]);
                    var before = current == null ? "" : await YamlOfAsync(caller, current.Name, current.Title, current.Description, current.Enabled, current.Definition, ct);
                    return [CheckCallout(check.Flows.FirstOrDefault()?.Issues ?? [], "The draft"), DiffBlock.Of(before, written, "yaml")];
                }),
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var next = await ReadDraftAsync(caller, args, ct);
                    if (await ExistsAsync(caller, next.FlowName, ct) == null)
                        return Result(await flows.CreateAsync(caller, new FlowCreateRequest { Name = JsonValue.Create(next.FlowName), Title = next.Title, Description = next.Description, Definition = next.Definition }, ct: ct));
                    return Result(await flows.SaveDraftAsync(caller, next.FlowName,
                        new FlowSaveRequest { Title = next.Title, Description = next.Description, Definition = next.Definition, ExpectedRevision = Take(args, "expectedRevision") }, ct: ct));
                }),
            },
            new()
            {
                Name = "flows_publish",
                Description = "Publishes the draft as a new version (it must be valid; the publisher must hold every permission the definition lists); a published flow can be run and enabled",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone(), ["note"] = McpSchema.Property("string", "A note kept with the version") }, "name"),
                RequiredPermissions = [FlowsPermissions.Publish],
                PreviewAsync = Previewed(async (args, caller, ct) =>
                {
                    // The checks of the publication, the ones the call runs (permissions, valid draft that changed, listed permissions, subflow runners, guards)
                    var (flow, _, _) = await flows.CheckPublishAsync(caller, NameArg(args), Take(args, "note"), ct);
                    var validation = await flows.ValidateAsync(caller, flow.Name, null, ct);
                    var published = await flows.PublishedDefinitionAsync(flow, ct);
                    Task<string> Render(JsonNode definition) => YamlOfAsync(caller, flow.Name, flow.Title, flow.Description, flow.Enabled, definition, ct);
                    return [CheckCallout(validation.Issues, "The draft"), DiffBlock.Of(published == null ? "" : await Render(published), await Render(flow.Draft), "yaml")];
                }),
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.PublishWithIssuesAsync(caller, NameArg(args), Take(args, "note"), ct))),
            },
            new()
            {
                Name = "flows_set_enabled",
                Description = "Enables or disables a published flow: while enabled its event and schedule triggers start runs",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone(), ["enabled"] = McpSchema.Property("boolean") }, "name", "enabled"),
                RequiredPermissions = [FlowsPermissions.Publish],
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.SetEnabledAsync(caller, NameArg(args), McpSchema.GetBoolean(args, "enabled") == true, ct))),
            },
            new()
            {
                Name = "flows_run",
                Description = "Runs a flow by hand with an optional input object (the published version, or the draft with draft: true). With wait: true it waits up to 60 seconds and returns the run and its steps statuses; otherwise it returns the run id, to read with flows_run_get",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["name"] = name.DeepClone(), ["input"] = McpSchema.Property("object", "The input of the manual trigger"),
                    ["draft"] = McpSchema.Property("boolean", "Run the draft instead of the published version", JsonValue.Create(false)),
                    ["wait"] = McpSchema.Property("boolean", "Wait for the run to finish (at most 60 s)", JsonValue.Create(false)),
                }, "name"),
                RequiredPermissions = [FlowsPermissions.Run],
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var runId = await flows.StartRunAsync(NameArg(args), new FlowRunRequest { Input = Take(args, "input"), Draft = McpSchema.GetBoolean(args, "draft") == true }, caller, ct: ct);
                    if (McpSchema.GetBoolean(args, "wait") != true) return Result(new { runId }, $"Run {runId} is queued");
                    var run = await flows.WaitForRunAsync(caller, runId, new FlowWaitOptions { Timeout = MaxWait }, ct);
                    var steps = await flows.StepsAsync(caller, runId, new FlowQuery { Size = "100" }, ct);
                    var finished = run.Status is "completed" or "failed" or "cancelled" or "timed_out";
                    var summary = Structured(run);
                    summary.Remove("definition");
                    summary.Remove("state");
                    summary["finished"] = finished;
                    summary["steps"] = new JsonArray([.. steps.Items.Select(x => (JsonNode?)new JsonObject
                    {
                        ["nodeId"] = x.NodeId, ["type"] = x.Type, ["status"] = x.Status, ["error"] = x.Error?.DeepClone(),
                    })]);
                    return McpToolResult.Ok($"Run {run.Id}: {run.Status}{(finished ? "" : " (still running)")}", summary);
                }),
            },
            new()
            {
                Name = "flows_runs",
                Description = "Lists runs, newest first, filtered by flow name or status (queued, running, waiting, completed, failed, cancelled, timed_out)",
                InputSchema = McpSchema.Object(Props(new JsonObject
                {
                    ["flow"] = McpSchema.Property("string", "A flow name"), ["status"] = McpSchema.Property("string", "One status or a comma separated list"),
                    ["waitingFor"] = McpSchema.Property("string", "Only runs that wait for these kinds (task, event, timer, retry, subflow, debugger, queue, worker; comma separated)"),
                    ["waitingOver"] = McpSchema.Property("string", "Only runs waiting for longer than this duration (30m, 1h, 2d)"),
                    ["debug"] = McpSchema.Property("boolean", "Only debug runs (true) or only ordinary ones (false)"),
                }, Paging)),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.RunsAsync(caller,
                    new FlowQuery
                    {
                        Flow = McpSchema.GetString(args, "flow"), Status = McpSchema.GetString(args, "status"), WaitingFor = McpSchema.GetString(args, "waitingFor"), WaitingOver = McpSchema.GetString(args, "waitingOver"),
                        Debug = McpSchema.GetBoolean(args, "debug") is { } dbg ? (dbg ? "true" : "false") : null, Page = Whole(args, "page"), Size = Whole(args, "size"),
                    }, ct))),
            },
            new()
            {
                Name = "flows_stats",
                Description = "The health of the flows over a range (1h, 24h or 7d): flows and enabled ones, runs now, runs in the range by status, durations, runs per bucket, the busiest flows and the failing ones",
                InputSchema = McpSchema.Object(new JsonObject { ["range"] = McpSchema.Property("string", "The range: 1h, 24h (default) or 7d") }),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                // A range that is not text is refused like a wrong one
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.StatsAsync(caller, args["range"] is null ? null : [args["range"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : args["range"]!.ToJsonString()], ct))),
            },
            new()
            {
                Name = "flows_run_explain",
                Description = "Why a run failed or where it is stuck: its status, what it waits for (waitingFor: a task, an event, a timer, a retry, a child run, the debugger, a full queue or a missing worker), the failing step with its error and rendered input, and for a debug run the trace of every step (evaluations, variables, decision, events)",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The run id") }, "id"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await flows.ExplainRunAsync(caller, McpSchema.GetString(args, "id") ?? "", ct))),
            },
            new()
            {
                Name = "flows_run_get",
                Description = "One run (status, input, output, error, state) with its first 100 steps (status, attempt, port, error per step)",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The run id") }, "id"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    var run = await flows.RunAsync(caller, id, ct);
                    var steps = await flows.StepsAsync(caller, id, new FlowQuery { Size = "100" }, ct);
                    var body = Structured(run);
                    body["steps"] = JsonSerializer.SerializeToNode(steps.Items, FlowsJsonAttribute.Options);
                    body["stepsTotal"] = steps.Total;
                    return Result(body);
                }),
            },
            new()
            {
                Name = "flows_run_retry",
                Description = "Retries a failed or timed out run from the step that failed",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The run id") }, "id"),
                RequiredPermissions = [FlowsPermissions.Run],
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    await flows.RetryAsync(caller, id, ct);
                    return Result(new { runId = id });
                }),
            },
            new()
            {
                Name = "flows_run_cancel",
                Description = "Cancels a run that has not finished; a running step gets the abort signal",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The run id") }, "id"),
                RequiredPermissions = [FlowsPermissions.Run],
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    await flows.CancelAsync(caller, id, ct);
                    return Result(new { runId = id, cancelRequested = true });
                }),
            },
            ..ActionTools(),
            ..TaskTools(),
        ];
        return Task.FromResult(tools);
    }

    private IReadOnlyList<McpToolDefinition> TaskTools() =>
    [
        new()
        {
            Name = "flows_tasks",
            Description = "Your open tasks in flows (those for you and those you claimed); status filters, scope all (flows:admin) lists every task",
            InputSchema = McpSchema.Object(Props(new JsonObject
            {
                ["status"] = McpSchema.Property("string", "open (default), completed, cancelled, expired; a comma separated list"), ["flow"] = McpSchema.Property("string", "A flow name"),
                ["scope"] = McpSchema.Property("string", "\"all\" for every task (flows:admin)"),
            }, Paging)),
            RequiredPermissions = [FlowTasks.Permission],
            Annotations = McpToolAnnotations.ReadOnly,
            CallAsync = Guarded(async (args, caller, ct) => Result(await tasks.ListAsync(caller, new FlowQuery
            {
                Status = McpSchema.GetString(args, "status"), Flow = McpSchema.GetString(args, "flow"), Scope = McpSchema.GetString(args, "scope"), Page = Whole(args, "page"), Size = Whole(args, "size"),
            }, ct))),
        },
        new()
        {
            Name = "flows_task_get",
            Description = "One task: description, form (parameters), outcomes, actors and state",
            InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The task id") }, "id"),
            RequiredPermissions = [FlowTasks.Permission],
            Annotations = McpToolAnnotations.ReadOnly,
            CallAsync = Guarded(async (args, caller, ct) => Result(await tasks.GetAsync(caller, McpSchema.GetString(args, "id") ?? "", ct))),
        },
        new()
        {
            Name = "flows_task_complete",
            Description = "Completes a task you may act on with one of its outcomes; the flow continues by that outcome. values are checked against its form",
            InputSchema = McpSchema.Object(new JsonObject
            {
                ["id"] = McpSchema.Property("string", "The task id"), ["outcome"] = McpSchema.Property("string", "One of the outcomes of the task"),
                ["values"] = McpSchema.Property("object", "The form values"), ["comment"] = McpSchema.Property("string"),
            }, "id", "outcome"),
            RequiredPermissions = [FlowTasks.Permission],
            CallAsync = Guarded(async (args, caller, ct) =>
            {
                var body = new JsonObject();
                if (args["outcome"] != null) body["outcome"] = args["outcome"]!.DeepClone();
                if (args["values"] != null) body["values"] = args["values"]!.DeepClone();
                if (args["comment"] != null) body["comment"] = args["comment"]!.DeepClone();
                return Result(await tasks.CompleteAsync(caller, McpSchema.GetString(args, "id") ?? "", body, ct));
            }),
        },
    ];

    private IReadOnlyList<McpToolDefinition> ActionTools()
    {
        var actionName = McpSchema.Property("string", "The action name (or id)");
        return
        [
            new()
            {
                Name = "flows_actions_list",
                Description = "Lists the custom actions (step types custom.<name> defined without code): name, title, group, origin (ui or code) and revision",
                InputSchema = McpSchema.Object(Props(new JsonObject { ["q"] = McpSchema.Property("string", "Text in the name or title") }, Paging)),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await actions.ListAsync(caller, new FlowQuery { Q = McpSchema.GetString(args, "q"), Page = Whole(args, "page"), Size = Whole(args, "size") }, ct))),
            },
            new()
            {
                Name = "flows_action_get",
                Description = "One custom action with its definition (inputs, run, output)",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = actionName.DeepClone() }, "name"),
                RequiredPermissions = [FlowsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await actions.GetAsync(caller, NameArg(args), ct))),
            },
            new()
            {
                Name = "flows_action_save",
                Description = "A custom action is a reusable step, not a flow (to create a flow use flows_import). Creates a custom action, or replaces it when it exists (the name cannot change). The definition is an object { name, title, inputs, permissions, run, output } (permissions: what the action may do, default none; the saver must hold each) or YAML/JSON text in `yaml`; nothing is saved when it has problems",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["definition"] = McpSchema.Property("object", "The action definition"), ["yaml"] = McpSchema.Property("string", "The action as YAML or JSON text (instead of definition)"),
                }),
                RequiredPermissions = [FlowsPermissions.Edit],
                PreviewAsync = Previewed(async (args, caller, ct) =>
                {
                    // The checks of the save, the ones the call runs (permission, definition, permissions to hold, runner of a flow action, code action)
                    var request = new FlowActionRequest { Definition = ActionDefinitionOf(args) };
                    var (definition, current) = await actions.CheckSaveAsync(caller, request, ct);
                    var issues = await actions.ValidateAsync(caller, request);
                    static string Render(JsonNode? value) => value == null ? "null" : value.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    return [CheckCallout(issues, "The action"), DiffBlock.Of(current == null ? "" : Render(current.Definition), Render(definition), "json")];
                }),
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    JsonNode? definition = McpSchema.GetString(args, "yaml") is { } text ? FlowActionText.Parse(text) : Take(args, "definition");
                    var name = definition is JsonObject o && o["name"] != null ? FlowExpression.ToText(o["name"]) : "";
                    FlowActionView? current = null;
                    try
                    {
                        current = await actions.GetAsync(caller, name, ct);
                    }
                    catch (FlowsException ex) when (ex.Code == "not_found")
                    {
                    }
                    return Result(current != null
                        ? await actions.UpdateAsync(caller, name, new FlowActionRequest { Definition = definition, ExpectedRevision = JsonValue.Create(current.Revision) }, ct)
                        : await actions.CreateAsync(caller, new FlowActionRequest { Definition = definition }, ct));
                }),
            },
            new()
            {
                Name = "flows_action_delete",
                Description = "Deletes a custom action; 409 in_use (with the flows) unless force is true, then flows that use it fail their step",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = actionName.DeepClone(), ["force"] = McpSchema.Property("boolean", null, JsonValue.Create(false)) }, "name"),
                RequiredPermissions = [FlowsPermissions.Edit],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    await actions.RemoveAsync(caller, NameArg(args), McpSchema.GetBoolean(args, "force") == true, ct);
                    return Result(new { deleted = NameArg(args) });
                }),
            },
            new()
            {
                Name = "flows_action_test",
                Description = "Runs a custom action once as the caller with the given input (not stored); needs flows:run and the permissions of the action kind (http:request for http, flows:run for flow)",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = actionName.DeepClone(), ["input"] = McpSchema.Property("object", "The values of the inputs") }, "name"),
                RequiredPermissions = [FlowsPermissions.Run],
                CallAsync = Guarded(async (args, caller, ct) => Result((await actions.TestAsync(caller, NameArg(args), Take(args, "input"), ct)).ToJson())),
            },
        ];
    }
}
