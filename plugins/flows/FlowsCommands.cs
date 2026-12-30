using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Expressions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Flows.Yaml;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The <c>flows</c> terminal commands (output v2): <c>list</c>, <c>show</c>, <c>validate</c>, <c>publish</c>, <c>enable</c>, <c>disable</c>,
/// <c>duplicate</c>, <c>delete</c>, <c>run</c>, <c>steps</c>, <c>stats</c>, <c>runs [list|show|cancel|retry|prune]</c> and the YAML ones: <c>check</c>, <c>export</c>, <c>import</c> (and <c>show --yaml</c>), and <c>sources [reload &lt;id&gt;]</c> for the definition sources. They run as the calling principal (a server
/// without sign-in: the system) and call <see cref="FlowsService"/>, so the API's permissions and audit apply; a refused or failed command is one
/// <c>Error:</c> line and exit code 1.
/// </summary>
public sealed class FlowsCommands : FlowsProcessor
{
    public FlowsCommands(IServiceProvider services) : base(services, "flows",
        "Flows: automations of triggers, commands, HTTP calls, events and notifications; their versions and runs")
    {
        Module = "flows";
        Icon = "🔀";
        Processors =
        [
            new FlowsList(services), new FlowsShow(services), new FlowsValidate(services), new FlowsPublish(services),
            new FlowsEnable(services, "enable"), new FlowsEnable(services, "disable"), new FlowsDuplicate(services), new FlowsDelete(services),
            new FlowsRun(services), new FlowsRuns(services), new FlowsSteps(services), new FlowsStatsCommand(services),
            new FlowsCheck(services), new FlowsExport(services), new FlowsImport(services), new FlowsSourcesCommand(services), new FlowsActionsCommand(services), new FlowsTasksCommand(services),
        ];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new FlowsList(Services).HandleOutputAsync(command, output, ct);
}

/// <summary>The base of the flows processors: the caller from the request (or the ambient caller), then the body; any failure is one <c>Error:</c> line.</summary>
public abstract class FlowsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected static readonly Dictionary<string, string> RunTones = new()
    {
        ["queued"] = CliTones.Info, ["running"] = CliTones.Info, ["waiting"] = CliTones.Warning, ["completed"] = CliTones.Success, ["failed"] = CliTones.Error,
        ["timed_out"] = CliTones.Error, ["cancelled"] = CliTones.Muted, ["skipped"] = CliTones.Muted,
    };

    protected FlowsProcessor(IServiceProvider services, string command, string description)
    {
        Services = services;
        Command = command;
        Description = description;
    }

    /// <summary>Resolved when a command runs: the commands are part of the container the service's own dependencies (the command executor) are built from.</summary>
    protected FlowsService Service => Services.GetRequiredService<FlowsService>();
    protected IServiceProvider Services { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            // The signed-in user, the ambient caller of a plugin's command run, or (a server without sign-in) the system
            var caller = Services.GetService<IHttpContextAccessor>().GetQdPrincipal() ?? FlowsService.SystemCaller;
            return await RunAsync(command, output, caller, cancellationToken);
        }
        catch (Exception ex) when (ex is FlowsException or ArgumentException or InvalidOperationException or JsonException)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) && v switch { bool b => b, string s => s == "true", JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch { string s when s.Length > 0 => s, JsonElement { ValueKind: JsonValueKind.String } e when e.GetString() is { Length: > 0 } s => s, _ => null } : null;

    /// <summary>A repeatable option: <c>--break a --break b</c> or <c>--break a,b</c>.</summary>
    protected static List<string> ListOf(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var v)) return [];
        IEnumerable<string> items = v switch
        {
            string s => [s],
            JsonElement { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(e => e.ToString()),
            JsonElement { ValueKind: JsonValueKind.String } e => [e.GetString() ?? ""],
            System.Collections.IEnumerable list when v is not string => list.Cast<object?>().Select(x => x?.ToString() ?? ""),
            _ => [],
        };
        return [.. items.SelectMany(x => x.Split(',')).Select(x => x.Trim()).Where(x => x.Length > 0)];
    }

    /// <summary><c>--mock &lt;step&gt;=&lt;port&gt;[:&lt;json&gt;]</c>: the step is not executed, it ends by that port with that output.</summary>
    protected static JsonObject ParseMocks(IEnumerable<string> specs)
    {
        var mocks = new JsonObject();
        foreach (var spec in specs)
        {
            var eq = spec.IndexOf('=');
            if (eq <= 0) throw FlowsException.InvalidRequest($"--mock {spec}: use <step>=<port>[:<json>]");
            var rest = spec[(eq + 1)..];
            var colon = rest.IndexOf(':');
            var port = colon < 0 ? rest : rest[..colon];
            var entry = new JsonObject { ["port"] = port.Length > 0 ? port : "out" };
            if (colon >= 0)
            {
                try
                {
                    entry["output"] = JsonNode.Parse(rest[(colon + 1)..]);
                }
                catch (JsonException)
                {
                    throw FlowsException.InvalidRequest($"--mock {spec}: the output after the colon must be JSON");
                }
            }
            mocks[spec[..eq]] = entry;
        }
        return mocks;
    }

    /// <summary>What a run waits for, in words (23.1).</summary>
    public static string WaitingText(FlowWaitingFor w)
    {
        var names = new Dictionary<string, string>
        {
            ["task"] = "a person (task)", ["event"] = "an event", ["timer"] = "a timer", ["retry"] = "its next attempt", ["subflow"] = "a child run", ["debugger"] = "the debugger", ["queue"] = "a free slot", ["worker"] = "a worker",
        };
        return $"waiting for {(names.TryGetValue(w.Kind, out var n) ? n : w.Kind)}{(w.NodeId != null ? $" at {w.NodeId}" : "")} since {w.Since}{(w.Until != null ? $", until {w.Until}" : "")}{(!string.IsNullOrEmpty(w.Detail) ? $" ({w.Detail})" : "")}";
    }

    protected static IReadOnlyList<string> Positionals(CliProcessCommand command) => QdValueHelpers.GetPositionals(command);

    protected static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String, bool required = false) =>
        new() { Name = name, Description = description, Type = type, Required = required };

    protected static CliCommandParameterDescriptor JsonParam() => Param("json", "Print the result as JSON", CommandParameterType.Boolean);

    protected static CliCommandParameterDescriptor YesParam() => Param("yes", "Confirm the action", CommandParameterType.Boolean);

    protected static int Json(ICliOutput output, object value)
    {
        output.Text(JsonSerializer.Serialize(value, new JsonSerializerOptions(FlowsJsonAttribute.Options) { WriteIndented = true }));
        return 0;
    }

    /// <summary>A command that takes a positional value (the flow name, the run id).</summary>
    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }

    protected static string NameOf(CliProcessCommand command, string usage) =>
        Positionals(command).FirstOrDefault() ?? throw new FlowsException(400, "invalid_input", $"name the flow: {usage}");

    /// <summary><c>--skip</c>/<c>--take</c> as the <c>page</c>/<c>size</c> of the lists.</summary>
    protected static (string Page, string Size) PageQuery(QdPageRequest page)
    {
        var size = Math.Min(Math.Max(page.Take, 1), 100);
        return ((page.Skip / size + 1).ToString(), size.ToString());
    }

    /// <summary>Final answer of a run for the terminal: status, output or error; exit code 0 only for completed.</summary>
    protected static int PrintRun(ICliOutput output, FlowRunView run)
    {
        var text = $"Run {run.Id}: {run.Status}";
        switch (run.Status)
        {
            case "completed": output.Success(text); break;
            case "cancelled": output.Warning(text); break;
            case "failed" or "timed_out": output.Error(text); break;
            default: output.Info(text); break;
        }
        if (run.Output != null) output.Text($"Output: {FlowExpression.CompactJson(run.Output)}");
        if (run.Error != null)
        {
            var nodeId = run.Error["nodeId"] is JsonValue n && n.TryGetValue<string>(out var id) && id.Length > 0 ? $" at {id}" : "";
            output.Error($"Error {run.Error["code"]}{nodeId}: {run.Error["message"]}");
        }
        return run.Status == "completed" ? 0 : 1;
    }
}

internal sealed class FlowsList : FlowsProcessor
{
    public FlowsList(IServiceProvider services) : base(services, "list", "Lists the flows: name, state, trigger and last run")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters =
        [
            Param("q", "Text in the name or title"), Param("enabled", "Only enabled (true) or disabled (false) flows"), JsonParam(), .. QdPaging.Parameters(),
        ];
        Examples = [new CliCommandExample("flows list --enabled true")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var (p, s) = PageQuery(page);
        var result = await Service.ListAsync(caller, new FlowQuery { Q = Text(command, "q"), Enabled = Text(command, "enabled"), Page = p, Size = s }, ct);
        if (Flag(command, "json")) return Json(output, result);
        if (result.Items.Count == 0)
        {
            output.Info("No flows.");
            return 0;
        }
        output.Table(
            result.Items.Select(f => new object?[]
            {
                f.Name, f.Title, f.Enabled ? "enabled" : "disabled", f.PublishedVersion == null ? "" : $"v{f.PublishedVersion}{(f.HasDraftChanges ? "*" : "")}", f.Trigger.Type,
                f.LastRun?.Status ?? "", f.LastRun?.StartedAt ?? "",
            }).ToList(),
            [Col.Code("Name"), Col.Text("Title"), Col.Status("State", new() { ["enabled"] = CliTones.Success, ["disabled"] = CliTones.Muted }), Col.Text("Version"), Col.Text("Trigger"), Col.Status("Last run", RunTones), Col.DateTime("Last started")],
            new CliTableOptions { Page = page, Total = result.Total, RowCommand = row => $"flows show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class FlowsShow : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsShow(IServiceProvider services) : base(services, "show", "One flow: state, trigger, steps and the problems of its draft")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [Param("yaml", "Print the flow as YAML", CommandParameterType.Boolean), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        if (Flag(command, "yaml"))
        {
            var text = await Service.ToYamlAsync(caller, new FlowYamlExportRequest { Ids = new JsonArray(NameOf(command, "flows show <name> --yaml")) }, ct);
            if (Flag(command, "json")) return Json(output, text);
            output.Text(text.Yaml.TrimEnd('\n'));
            return 0;
        }
        var flow = await Service.GetAsync(caller, NameOf(command, "flows show <name>"), ct);
        if (Flag(command, "json")) return Json(output, flow);
        output.Heading($"{flow.Name}: {flow.Title}", icon: "file");
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("State", flow.Enabled ? "enabled" : "disabled"),
            new("Published", flow.PublishedVersion == null ? "not yet" : $"v{flow.PublishedVersion}{(flow.HasDraftChanges ? " (the draft has changes)" : "")}"),
            new("Trigger", flow.Trigger.Type), new("Origin", flow.Origin), new("Draft revision", flow.DraftRevision.ToString()), new("Description", flow.Description),
        });
        var edges = (flow.Definition["edges"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        output.Table(
            ((flow.Definition["nodes"] as JsonArray)?.OfType<JsonObject>() ?? []).Select(n =>
            {
                var id = (string?)n["id"];
                return new object?[] { id, (string?)n["type"], string.Join(", ", edges.Where(e => (string?)e["from"] == id).Select(e => $"{(string?)e["port"]}→{(string?)e["to"]}")) };
            }).ToList(),
            [Col.Code("Step"), Col.Text("Type"), Col.Text("Next")]);
        foreach (var issue in flow.Issues)
        {
            var line = $"{issue.Field}: {issue.Message}";
            if (issue.Severity == "error") output.Error(line);
            else output.Warning(line);
        }
        return 0;
    }
}

internal sealed class FlowsValidate : FlowsProcessor
{
    public FlowsValidate(IServiceProvider services) : base(services, "validate", "Checks the draft of a flow and lists the problems")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var result = await Service.ValidateAsync(caller, NameOf(command, "flows validate <name>"), null, ct);
        if (Flag(command, "json")) Json(output, result);
        else if (result.Valid && result.Issues.Count == 0) output.Success("The draft is valid.");
        else
        {
            output.Table(
                result.Issues.Select(i => new object?[] { i.Severity, i.Code, i.Field ?? "", i.Message }).ToList(),
                [Col.Status("Severity", new() { ["error"] = CliTones.Error, ["warning"] = CliTones.Warning }), Col.Code("Code"), Col.Text("Field"), Col.Text("Message")]);
            if (result.Valid) output.Success("The draft is valid (warnings only).");
        }
        return result.Valid ? 0 : 1;
    }
}

internal sealed class FlowsPublish : FlowsProcessor
{
    public FlowsPublish(IServiceProvider services) : base(services, "publish", "Publishes the draft of a flow as a new version")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Publish];
        Parameters = [Param("note", "A note kept with the version"), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "flows publish <name>");
        var published = await Service.PublishWithIssuesAsync(caller, name, Text(command, "note") is { } note ? JsonValue.Create(note) : null, ct);
        if (Flag(command, "json")) return Json(output, published);
        output.Success($"{name} is published as version {published.Version}.");
        return 0;
    }
}

internal sealed class FlowsEnable : FlowsProcessor
{
    private readonly bool _enable;

    public FlowsEnable(IServiceProvider services, string command) : base(services, command,
        command == "enable" ? "Enables a published flow: its event and schedule triggers act" : "Disables a flow: its triggers stop acting (runs in progress finish)")
    {
        _enable = command == "enable";
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Publish];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, $"flows {Command} <name>");
        var flow = await Service.SetEnabledAsync(caller, name, _enable, ct);
        if (Flag(command, "json")) return Json(output, flow);
        output.Success($"{name} is {Command}d.");
        return 0;
    }
}

internal sealed class FlowsDuplicate : FlowsProcessor
{
    public FlowsDuplicate(IServiceProvider services) : base(services, "duplicate", "Copies a flow (its draft) under a new name")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Edit];
        Parameters = [Param("as", "The new name", required: true), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "flows duplicate <name> --as <new-name>");
        var flow = await Service.DuplicateAsync(caller, name, new FlowDuplicateRequest { Name = Text(command, "as") is { } copy ? JsonValue.Create(copy) : null }, ct);
        if (Flag(command, "json")) return Json(output, flow);
        output.Success($"{flow.Name} created from the draft.");
        return 0;
    }
}

internal sealed class FlowsDelete : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public FlowsDelete(IServiceProvider services) : base(services, "delete", "Deletes a flow and its runs (needs --yes; --force also when runs are active)")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Edit];
        Parameters = [YesParam(), Param("force", "Delete even when runs are active (they are cancelled)", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "flows delete <name> --yes [--force]");
        if (!Flag(command, "yes")) throw new ArgumentException($"this deletes {name} and its runs: add --yes to confirm");
        await Service.RemoveAsync(caller, name, Flag(command, "force"), ct);
        output.Success($"{name} is deleted.");
        return 0;
    }
}

internal sealed class FlowsRun : FlowsProcessor
{
    public FlowsRun(IServiceProvider services) : base(services, "run", "Runs a flow by hand: --input <json>, --draft for the draft, --wait for the final status; --debug to trace and pause it; `run show|trace|debug <id>`")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Run];
        Processors = [new FlowsRunShow(services), new FlowsRunTrace(services), new FlowsRunDebug(services)];
        Parameters =
        [
            Param("debug", "A debug run: it records a trace per step and can be paused", CommandParameterType.Boolean), Param("pause", "Pause before the first step (first) or before every step (each)"),
            Param("break", "Pause before this step (repeat or comma separate)"), Param("mock", "Do not run a step: --mock <step>=<port>[:<json output>]"), Param("from-run", "Use the input and trigger payload of this run"),
            Param("input", "The input as JSON: --input '{\"name\":\"Ana\"}'"), Param("draft", "Run the draft instead of the published version", CommandParameterType.Boolean),
            Param("wait", "Wait for the run to finish (exit code 1 unless completed)", CommandParameterType.Boolean), JsonParam(),
        ];
        Examples = [new CliCommandExample("flows run hello --input '{\"name\":\"Ana\"}' --wait")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "flows run <name> [--input <json>] [--draft] [--wait]");
        JsonNode? input = null;
        if (Text(command, "input") is { } raw)
        {
            try
            {
                input = JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
                throw new ArgumentException("--input must be valid JSON");
            }
        }
        var breakpoints = ListOf(command, "break");
        var mocks = ParseMocks(ListOf(command, "mock"));
        var runId = await Service.StartRunAsync(name, new FlowRunRequest
        {
            Input = input, Draft = Flag(command, "draft"), FromRun = Text(command, "from-run") ?? Text(command, "fromRun"), Debug = Flag(command, "debug"),
            Pause = Text(command, "pause") is { } pause ? JsonValue.Create(pause) : null,
            Breakpoints = breakpoints.Count > 0 ? new JsonArray([.. breakpoints.Select(b => (JsonNode?)JsonValue.Create(b))]) : null,
            Mocks = mocks.Count > 0 ? mocks : null,
        }, caller, ct: ct);
        if (!Flag(command, "wait"))
        {
            if (Flag(command, "json")) return Json(output, new { runId });
            output.Success($"Run {runId} is queued.");
            return 0;
        }
        var run = await Service.WaitForRunAsync(caller, runId, null, ct);
        if (Flag(command, "json"))
        {
            Json(output, run);
            return run.Status == "completed" ? 0 : 1;
        }
        return PrintRun(output, run);
    }
}

internal sealed class FlowsRunShow : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsRunShow(IServiceProvider services) : base(services, "show", "A run: its status and, when it is queued or waiting, what it waits for")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("name the run: flows run show <id>");
        var run = await Service.RunAsync(caller, id, ct);
        if (Flag(command, "json")) return Json(output, run);
        output.Info($"Run {run.Id} of {run.FlowName}{(run.Debug ? " (debug)" : "")}: {run.Status}");
        if (run.WaitingFor != null) output.Warning($"It is {WaitingText(run.WaitingFor)}");
        if (run.Error != null) output.Error($"Error {run.Error["code"]}{(TextOfNode(run.Error["nodeId"]) is { Length: > 0 } n ? $" at {n}" : "")}: {run.Error["message"]}");
        return 0;
    }

    private static string? TextOfNode(JsonNode? node) => node == null ? null : FlowExpression.ToText(node);
}

internal sealed class FlowsRunTrace : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsRunTrace(IServiceProvider services) : base(services, "trace", "The trace of a debug run: per step its evaluations, decision and events (--step <id> for one step)")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [Param("step", "Only this step"), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("name the run: flows run trace <id> [--step <id>]");
        var only = Text(command, "step");
        var explained = await Service.ExplainRunAsync(caller, id, ct);
        var steps = ((JsonArray)explained["steps"]!).OfType<JsonObject>().Where(s => only == null || (string?)s["nodeId"] == only).ToList();
        if (Flag(command, "json")) return Json(output, new JsonArray([.. steps.Select(s => (JsonNode?)s.DeepClone())]));
        if (!(bool)explained["debug"]!) output.Warning("This is not a debug run: nothing was recorded. Start one with flows run <name> --debug.");
        foreach (var s in steps)
        {
            output.Heading($"{s["nodeId"]} (visit {s["visit"]}): {s["status"]}{(s["port"] is { } port ? $" by {port}" : "")}", icon: "file");
            if (s["trace"] is not JsonObject t) continue;
            foreach (var e in (t["evaluations"] as JsonArray ?? []).OfType<JsonObject>()) output.Text($"  {e["path"]}: {e["source"]}  ->  {FlowExpression.CompactJson(e["value"])}");
            if (t["decision"] is JsonObject d) output.Text($"  decision: {d["expression"]} = {FlowExpression.CompactJson(d["value"])}, took {d["port"]}");
            if (t["mocked"] is JsonValue m && m.TryGetValue<bool>(out var mocked) && mocked) output.Text("  mocked: the step was not executed");
            if (t["vars"] is JsonObject { Count: > 0 } vars) output.Text($"  vars: {FlowExpression.CompactJson(vars)}");
            foreach (var e in (t["events"] as JsonArray ?? []).OfType<JsonObject>()) output.Text($"  {e["at"]} {e["what"]}{(e["detail"] != null ? $": {e["detail"]}" : "")}");
        }
        return 0;
    }
}

internal sealed class FlowsRunDebug : FlowsProcessor
{
    public FlowsRunDebug(IServiceProvider services) : base(services, "debug", "Answers a paused debug run: flows run debug <id> step|continue|stop")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Run, FlowsPermissions.Edit];
        Parameters = [Param("break", "Replace the breakpoints (repeat or comma separate)"), Param("mock", "Replace the mocks: <step>=<port>[:<json>]"), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var words = Positionals(command);
        if (words.Count < 2) throw new ArgumentException("usage: flows run debug <id> step|continue|stop");
        var body = new JsonObject { ["action"] = words[1] };
        if (command.Args.ContainsKey("break")) body["breakpoints"] = new JsonArray([.. ListOf(command, "break").Select(b => (JsonNode?)JsonValue.Create(b))]);
        if (command.Args.ContainsKey("mock")) body["mocks"] = ParseMocks(ListOf(command, "mock"));
        var answered = await Service.DebugActionAsync(caller, words[0], body, ct);
        if (Flag(command, "json")) return Json(output, answered);
        output.Success($"Run {answered["runId"]}: {answered["action"]}.");
        return 0;
    }
}

internal sealed class FlowsSteps : FlowsProcessor
{
    public FlowsSteps(IServiceProvider services) : base(services, "steps", "The step catalog: type, group, title, availability and the permissions it needs")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var catalog = Service.StepCatalog(caller);
        if (Flag(command, "json")) return Task.FromResult(Json(output, catalog));
        output.Table(
            catalog.Select(s => new object?[] { s.Type, s.Group, s.Title, s.Available, string.Join(", ", s.RequiredPermissions) }).ToList(),
            [Col.Code("Type"), Col.Text("Group"), Col.Text("Title"), Col.Bool("Available"), Col.Text("Permissions")]);
        return Task.FromResult(0);
    }
}

internal sealed class FlowsStatsCommand : FlowsProcessor
{
    public FlowsStatsCommand(IServiceProvider services) : base(services, "stats", "How the flows are doing: runs now, runs in a range by status, durations, the busiest and the failing flows")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [Param("range", "The range: 1h, 24h (default) or 7d"), JsonParam()];
    }

    private static string Ms(long? v) => v is not { } ms ? "-" : ms < 1000 ? $"{ms} ms" : $"{(ms / 1000.0).ToString(ms < 10_000 ? "F2" : "F1", System.Globalization.CultureInfo.InvariantCulture)} s";

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var range = Text(command, "range");
        var stats = await Service.StatsAsync(caller, range == null ? null : [range], ct);
        if (Flag(command, "json")) return Json(output, stats);
        output.Heading($"Flows: the last {stats.Range}", icon: "file");
        output.KeyValue(new List<KeyValuePair<string, object?>> { new("Flows", $"{stats.Flows.Total} ({stats.Flows.Enabled} enabled)") });
        output.Heading("Now", level: 2);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Running", stats.Now.Running.ToString()), new("Waiting", stats.Now.Waiting.ToString()), new("Queued", stats.Now.Queued.ToString()), new("Waiting since", stats.Now.WaitingSince ?? "-"),
        });
        output.Heading("Runs", level: 2);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Total", stats.Runs.Total.ToString()), new("Completed", stats.Runs.Completed.ToString()), new("Failed", stats.Runs.Failed.ToString()), new("Timed out", stats.Runs.TimedOut.ToString()),
            new("Cancelled", stats.Runs.Cancelled.ToString()), new("Active", stats.Runs.Active.ToString()),
        });
        output.Heading("Duration", level: 2);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Average", Ms(stats.DurationMs.Avg)), new("p95", Ms(stats.DurationMs.P95)), new("Longest", Ms(stats.DurationMs.Max)), new("Runs measured", stats.DurationMs.Sample.ToString()),
        });
        if (stats.Runs.Total == 0)
        {
            output.Info($"No runs in the last {stats.Range}.");
            return 0;
        }
        output.Heading("Top flows", level: 2);
        output.Table(
            stats.TopFlows.Select(f => new object?[] { f.FlowName, f.Runs, f.Failed, f.AvgMs == null ? "" : Ms(f.AvgMs), f.LastRunAt }).ToList(),
            [Col.Text("Flow"), Col.Number("Runs"), Col.Number("Failed"), Col.Text("Average"), Col.DateTime("Last run")]);
        if (stats.Failing.Count > 0)
        {
            output.Heading("Failing flows", level: 2);
            output.Table(
                stats.Failing.Select(f => new object?[] { f.FlowName, f.Failed, f.LastFailedAt, f.LastError ?? "" }).ToList(),
                [Col.Text("Flow"), Col.Number("Failed"), Col.DateTime("Last failed"), Col.Code("Last error")]);
        }
        return 0;
    }
}

internal sealed class FlowsCheck : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsCheck(IServiceProvider services) : base(services, "check", "Checks YAML text and lists the problems as line:column code message; nothing is saved (exit 1 when there are any)")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [Param("definition", "The flow as YAML or JSON text", CommandParameterType.String, required: true), JsonParam()];
        Examples = [new CliCommandExample("flows check --definition 'name: x\\ntrigger:\\n  type: manual'")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var yaml = Text(command, "definition");
        var result = await Service.YamlCheckAsync(caller, yaml == null ? null : JsonValue.Create(yaml), null, ct);
        if (Flag(command, "json")) Json(output, result);
        else if (result.Errors.Count == 0)
            output.Success($"{result.Flows.Count} flow(s) read without problems{(result.Flows.Count > 0 ? $": {string.Join(", ", result.Flows.Select(f => f.Name))}" : "")}.");
        else foreach (var e in result.Errors) output.Error($"{e.Line}:{e.Column} {e.Code} {e.Message}");
        return result.Errors.Count == 0 ? 0 : 1;
    }
}

internal sealed class FlowsExport : FlowsProcessor
{
    public FlowsExport(IServiceProvider services) : base(services, "export", "Prints a flow as YAML (--json: { yaml })")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var result = await Service.ToYamlAsync(caller, new FlowYamlExportRequest { Ids = new JsonArray(NameOf(command, "flows export <name>")) }, ct);
        if (Flag(command, "json")) return Json(output, result);
        output.Text(result.Yaml.TrimEnd('\n'));
        return 0;
    }
}

internal sealed class FlowsImport : FlowsProcessor
{
    public FlowsImport(IServiceProvider services) : base(services, "import", "Imports the flows of YAML or JSON text as drafts, all or none (--overwrite replaces the draft of an existing flow)")
    {
        RequiredPermissions = [FlowsPermissions.Edit];
        Parameters =
        [
            Param("definition", "The flow as YAML or JSON text", CommandParameterType.String, required: true),
            Param("overwrite", "Replace the draft of a flow of the same name", CommandParameterType.Boolean), JsonParam(),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        try
        {
            var yaml = Text(command, "definition");
            var result = await Service.ImportYamlAsync(caller, yaml == null ? null : JsonValue.Create(yaml), JsonValue.Create(Flag(command, "overwrite")), ct);
            if (Flag(command, "json")) return Json(output, result);
            foreach (var f in result.Flows) output.Success($"{f.Name} {(f.Created ? "created" : "replaced")}.");
            return 0;
        }
        catch (FlowsException ex) when (ex.Code == "invalid_yaml" && !Flag(command, "json"))
        {
            foreach (var e in ex.Details?["errors"] as JsonArray ?? [])
                output.Error($"{e?["line"]}:{e?["column"]} {e?["code"]} {e?["message"]}");
            output.Error("Error: nothing was imported");
            return 1;
        }
    }
}

internal sealed class FlowsRuns : FlowsProcessor
{
    public FlowsRuns(IServiceProvider services) : base(services, "runs", "Runs: list (default), show, cancel, retry, prune")
    {
        Processors = [new FlowsRunsList(services), new FlowsRunsShow(services), new FlowsRunsAction(services, "cancel"), new FlowsRunsAction(services, "retry"), new FlowsRunsPrune(services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new FlowsRunsList(Services).HandleOutputAsync(command, output, ct);
}

internal sealed class FlowsRunsList : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsRunsList(IServiceProvider services) : base(services, "list", "Lists runs, newest first")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters =
        [
            Param("flow", "Only runs of this flow"), Param("status", "queued, running, waiting, completed, failed, cancelled, timed_out (a comma separated list)"),
            Param("waiting-for", "Only runs waiting for these kinds: task, event, timer, retry, subflow, debugger, queue, worker"), Param("waiting-over", "Only runs waiting longer than this (30m, 1h, 2d)"),
            Param("debug", "Only debug runs", CommandParameterType.Boolean), JsonParam(), .. QdPaging.Parameters(),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var (p, s) = PageQuery(page);
        var result = await Service.RunsAsync(caller, new FlowQuery
        {
            Flow = Text(command, "flow"), Status = Text(command, "status"), WaitingFor = Text(command, "waiting-for") ?? Text(command, "waitingFor"),
            WaitingOver = Text(command, "waiting-over") ?? Text(command, "waitingOver"), Debug = Flag(command, "debug") ? "true" : null, Page = p, Size = s,
        }, ct);
        if (Flag(command, "json")) return Json(output, result);
        if (result.Items.Count == 0)
        {
            output.Info("No runs.");
            return 0;
        }
        output.Table(
            result.Items.Select(r => new object?[] { r.Id, r.FlowName + (r.Debug ? " (debug)" : ""), r.Status, r.WaitingFor != null ? WaitingText(r.WaitingFor) : "", r.StartedBy?.UserName ?? "", r.CreatedAt, r.CompletedAt ?? "" }).ToList(),
            [Col.Code("Run"), Col.Text("Flow"), Col.Status("Status", RunTones), Col.Text("Waiting for"), Col.Text("Started by"), Col.DateTime("Created"), Col.DateTime("Completed")],
            new CliTableOptions { Page = page, Total = result.Total, RowCommand = row => $"flows runs show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class FlowsRunsShow : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public FlowsRunsShow(IServiceProvider services) : base(services, "show", "One run with its steps")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("name the run: flows runs show <id>");
        var run = await Service.RunAsync(caller, id, ct);
        var steps = await Service.StepsAsync(caller, id, new FlowQuery { Size = "100" }, ct);
        if (Flag(command, "json"))
        {
            var body = JsonSerializer.SerializeToNode(run, FlowsJsonAttribute.Options)!.AsObject();
            body["steps"] = JsonSerializer.SerializeToNode(steps.Items, FlowsJsonAttribute.Options);
            return Json(output, body);
        }
        output.Heading($"Run {run.Id}", icon: "file");
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Flow", $"{run.FlowName}{(run.FlowVersion > 0 ? $" v{run.FlowVersion}" : " (draft)")}"), new("Status", run.Status), new("Created", run.CreatedAt), new("Completed", run.CompletedAt ?? ""),
            new("Error", run.Error != null ? $"{run.Error["code"]}: {run.Error["message"]}" : ""), new("Output", run.Output == null ? "" : FlowExpression.CompactJson(run.Output)),
        });
        output.Table(
            steps.Items.Select(s => new object?[] { s.Seq, s.NodeId, s.Type, s.Status, s.Attempt, s.Port ?? "", (string?)s.Error?["message"] ?? "" }).ToList(),
            [Col.Number("#"), Col.Code("Step"), Col.Text("Type"), Col.Status("Status", RunTones), Col.Number("Attempt"), Col.Text("Port"), Col.Text("Error")]);
        return 0;
    }
}

internal sealed class FlowsRunsAction : FlowsProcessor
{
    private readonly bool _cancel;

    public FlowsRunsAction(IServiceProvider services, string command) : base(services, command,
        command == "cancel" ? "Cancels a run (a running step gets the abort signal)" : "Retries a failed or timed out run from the step that failed")
    {
        _cancel = command == "cancel";
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Run];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException($"name the run: flows runs {Command} <id>");
        if (_cancel) await Service.CancelAsync(caller, id, ct);
        else await Service.RetryAsync(caller, id, ct);
        // The answers of the API
        if (Flag(command, "json")) return Json(output, _cancel ? new { runId = id, cancelRequested = true } : (object)new { runId = id });
        output.Success(_cancel ? $"Run {id} is being cancelled." : $"Run {id} is queued again.");
        return 0;
    }
}

internal sealed class FlowsRunsPrune : FlowsProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public FlowsRunsPrune(IServiceProvider services) : base(services, "prune", "Deletes finished runs older than a duration (needs --yes)")
    {
        RequiredPermissions = [FlowsPermissions.Admin];
        Parameters = [Param("older", "Older than: 30d, 12h, 90m (at least 1m)", required: true), YesParam(), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var older = Text(command, "older");
        var ms = older == null ? null : FlowModel.ParseDuration(older);
        if (ms == null) throw new ArgumentException("--older must be a duration such as 30d, 12h or 90m");
        if (!Flag(command, "yes")) throw new ArgumentException($"this deletes finished runs older than {older}: add --yes to confirm");
        var removed = await Service.PruneRunsAsync(caller, TimeSpan.FromMilliseconds(ms.Value), ct);
        if (Flag(command, "json")) return Json(output, new { removed });
        output.Success($"{removed} run(s) deleted.");
        return 0;
    }
}

internal sealed class FlowsSourcesCommand : FlowsProcessor
{
    public FlowsSourcesCommand(IServiceProvider services) : base(services, "sources",
        "The flow definition sources (code, files, directory, package, plugins) with their state; `sources reload <id>` reloads one")
    {
        RequiredPermissions = [FlowsPermissions.Admin];
        Parameters = [JsonParam()];
        Processors = [new FlowsSourcesReload(services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var sources = Service.ListSources(caller);
        if (Flag(command, "json")) return Task.FromResult(Json(output, sources));
        output.Table(
            sources.Select(s => new object?[] { s.Id, s.Title, s.Kind, s.Mode, s.Flows, s.LastLoadedAt ?? "", s.Error ?? "" }).ToList(),
            [Col.Code("Id"), Col.Text("Title"), Col.Text("Kind"), Col.Text("Mode"), Col.Number("Flows"), Col.Text("Loaded"), Col.Text("Error")],
            new CliTableOptions { RowCommand = row => sources.First(s => s.Id == (string)((object?[])row)[0]!) is { Reloadable: true } s ? $"flows sources reload {s.Id}" : "flows sources" });
        return Task.FromResult(0);
    }
}

internal sealed class FlowsSourcesReload : FlowsProcessor
{
    public FlowsSourcesReload(IServiceProvider services) : base(services, "reload", "Reloads a definition source now (flows sources reload <id>); a fault keeps the previous flows and exits 1")
    {
        TakesValue();
        RequiredPermissions = [FlowsPermissions.Admin];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("name the source: flows sources reload <id>");
        var info = await Service.ReloadSourceAsync(caller, id, ct);
        if (Flag(command, "json")) return Json(output, info);
        output.Success($"Source {id} reloaded: {info.Flows} flow(s).");
        return 0;
    }
}
