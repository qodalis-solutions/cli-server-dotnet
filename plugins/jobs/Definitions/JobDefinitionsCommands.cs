using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Expressions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>
/// The <c>jobs</c> terminal command (output v2): <c>list</c> (the scheduler's jobs), <c>trigger</c> and <c>definitions</c> for the jobs defined at runtime:
/// <c>list</c>, <c>show [--yaml]</c>, <c>create</c>, <c>update</c>, <c>delete</c>, <c>test</c>, <c>versions</c>, <c>restore</c>, <c>check</c>, <c>import</c>, <c>export</c>. They run as the calling
/// principal (a server without sign-in: the system) and call <see cref="JobDefinitionsService"/>, so the API's permissions and audit apply; a refused or failed command is one
/// <c>Error:</c> line and exit code 1.
/// </summary>
public sealed class JobsCommands : JobsProcessor
{
    public JobsCommands(IServiceProvider services) : base(services, "jobs", "Jobs: the scheduler's jobs, and jobs defined at runtime (jobs definitions ...)")
    {
        Module = "jobs";
        Icon = "⏱️";
        Processors = [new JobsList(services), new JobsTrigger(services), new JobsDefinitionsRoot(services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new JobsList(Services).HandleOutputAsync(command, output, ct);
}

/// <summary>The base of the jobs processors: the caller from the request (or the ambient caller), then the body; any failure is one <c>Error:</c> line.</summary>
public abstract class JobsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected static readonly Dictionary<string, string> RunTones = new()
    {
        ["completed"] = CliTones.Success, ["failed"] = CliTones.Error, ["timed_out"] = CliTones.Error, ["cancelled"] = CliTones.Muted, ["running"] = CliTones.Info,
    };

    protected JobsProcessor(IServiceProvider services, string command, string description)
    {
        Services = services;
        Command = command;
        Description = description;
    }

    /// <summary>Resolved when a command runs: the commands are part of the container the service's own dependencies are built from.</summary>
    protected JobDefinitionsService Service => Services.GetRequiredService<JobDefinitionsService>();
    protected IServiceProvider Services { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            // The signed-in user, the ambient caller of a plugin's command run, or (a server without sign-in) the system
            var caller = Services.GetService<IHttpContextAccessor>().GetQdPrincipal() ?? JobDefinitionsService.SystemCaller;
            return await RunAsync(command, output, caller, cancellationToken);
        }
        catch (Exception ex) when (ex is JobDefinitionException or ArgumentException or InvalidOperationException or JsonException or Qodalis.Server.Parameters.ParameterValuesException)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) && v switch { bool b => b, string s => s == "true", JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch
        {
            string s when s.Length > 0 => s,
            JsonElement { ValueKind: JsonValueKind.String } e when e.GetString() is { Length: > 0 } s => s,
            JsonElement { ValueKind: JsonValueKind.Number } n => n.ToString(),
            int i => i.ToString(),
            long l => l.ToString(),
            double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        } : null;

    protected static IReadOnlyList<string> Positionals(CliProcessCommand command) => QdValueHelpers.GetPositionals(command);

    protected static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String, bool required = false) =>
        new() { Name = name, Description = description, Type = type, Required = required };

    protected static CliCommandParameterDescriptor JsonParam() => Param("json", "Print the result as JSON", CommandParameterType.Boolean);

    protected static CliCommandParameterDescriptor ParamsParam() => Param("params", "The job's parameters as JSON: --params '{\"name\":\"Ana\"}'");

    /// <summary><c>--params &lt;json&gt;</c>: an object, or null when it is not given.</summary>
    protected static JsonObject? ParamsOf(CliProcessCommand command)
    {
        if (Text(command, "params") is not { } text) return null;
        JsonNode? values;
        try
        {
            values = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new JobDefinitionException(400, "invalid_input", "--params must be JSON", "params");
        }
        return values as JsonObject ?? throw new JobDefinitionException(400, "invalid_input", "--params must be a JSON object", "params");
    }

    protected static CliCommandParameterDescriptor YesParam() => Param("yes", "Confirm the action", CommandParameterType.Boolean);

    protected static CliCommandParameterDescriptor DefinitionParam() => Param("definition", "The job as YAML or JSON text", CommandParameterType.String, required: true);

    protected static int Json(ICliOutput output, JsonNode value)
    {
        output.Text(value.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    /// <summary>A command that takes a positional value (the job name).</summary>
    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }

    protected static string NameOf(CliProcessCommand command, string usage, int index = 0) =>
        Positionals(command).Skip(index).FirstOrDefault() ?? throw new JobDefinitionException(400, "invalid_input", $"name the job: {usage}");

    /// <summary><c>--skip</c>/<c>--take</c> as the <c>page</c>/<c>size</c> of the lists.</summary>
    protected static JobQuery PageQuery(QdPageRequest page, string? q = null)
    {
        var size = Math.Min(Math.Max(page.Take, 1), 100);
        return new JobQuery { Page = (page.Skip / size + 1).ToString(), Size = size.ToString(), Q = q };
    }

    /// <summary>The problems of a YAML refusal, one per line (<c>line:column code message</c>).</summary>
    protected static bool PrintYamlErrors(ICliOutput output, JobDefinitionException ex)
    {
        if (ex.Code != "invalid_yaml") return false;
        foreach (var e in ex.Details?["errors"] as JsonArray ?? [])
            output.Error($"{e?["line"]}:{e?["column"]} {e?["code"]} {e?["message"]}");
        return true;
    }
}

internal sealed class JobsList : JobsProcessor
{
    public JobsList(IServiceProvider services) : base(services, "list", "Lists every job of the scheduler: id, origin, state, schedule and last run")
    {
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var scheduler = Services.GetRequiredService<QdJobScheduler>();
        var jobs = scheduler.Jobs.Values.OrderBy(j => j.Id, StringComparer.Ordinal).ToList();
        string Origin(JobRegistration j) => j.Job is RuntimeJob r ? r.Origin : JobOrigins.Code;
        string When(JobRegistration j) => j.Options.Schedule ?? (j.Options.Interval is { } i ? $"{(long)i.TotalMilliseconds} ms" : "");
        if (Flag(command, "json"))
            return Task.FromResult(Json(output, new JsonArray([.. jobs.Select(j => (JsonNode?)new JsonObject
            {
                ["id"] = j.Id, ["origin"] = Origin(j), ["status"] = j.Status.ToString().ToLowerInvariant(), ["schedule"] = j.Options.Schedule, ["interval"] = (long?)j.Options.Interval?.TotalMilliseconds,
                ["lastRunStatus"] = j.LastRunStatus, ["lastRunAt"] = j.LastRunAt,
            })])));
        if (jobs.Count == 0)
        {
            output.Info("No jobs.");
            return Task.FromResult(0);
        }
        output.Table(
            jobs.Select(j => new object?[] { j.Id, Origin(j), j.Status.ToString().ToLowerInvariant(), When(j), j.LastRunStatus ?? "", j.LastRunAt?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? "" }).ToList(),
            [Col.Code("Id"), Col.Text("Origin"), Col.Text("State"), Col.Text("When"), Col.Status("Last run", RunTones), Col.DateTime("Last started")]);
        return Task.FromResult(0);
    }
}

internal sealed class JobsTrigger : JobsProcessor
{
    public JobsTrigger(IServiceProvider services) : base(services, "trigger", "Runs a job now (its id or name); --params <json> gives the values of its parameters (defaults fill the rest)")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Manage];
        Parameters = [ParamsParam(), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var wanted = NameOf(command, "jobs trigger <id|name> [--params <json>]");
        var scheduler = Services.GetRequiredService<QdJobScheduler>();
        var job = scheduler.Jobs.TryGetValue(wanted, out var byId) ? byId : scheduler.Jobs.Values.FirstOrDefault(j => j.Options.Name == wanted)
            ?? throw new JobDefinitionException(404, "not_found", $"job {wanted} not found");
        var outcome = await scheduler.TriggerWithOutcomeAsync(job.Id, ParamsOf(command), ct);
        await new JobEvents(Services.GetService<IQdEventBus>(), caller.UserName).TriggeredAsync(job.Id);
        if (Flag(command, "json")) return Json(output, new JsonObject { ["ok"] = true, ["id"] = job.Id, ["queued"] = outcome == QdJobTriggerOutcome.Queued });
        output.Success(outcome == QdJobTriggerOutcome.Queued ? $"{job.Id} queued." : $"{job.Id} triggered.");
        return 0;
    }
}

internal sealed class JobsDefinitionsRoot : JobsProcessor
{
    public JobsDefinitionsRoot(IServiceProvider services) : base(services, "definitions", "Jobs defined at runtime: list (default), show [--yaml], create, update, delete, test, versions, restore, check, import, export")
    {
        Processors =
        [
            new DefinitionsList(services), new DefinitionsShow(services), new DefinitionsCreate(services), new DefinitionsUpdate(services), new DefinitionsDelete(services), new DefinitionsTest(services),
            new DefinitionsVersions(services), new DefinitionsRestore(services), new DefinitionsCheck(services), new DefinitionsImport(services), new DefinitionsExport(services),
        ];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new DefinitionsList(Services).HandleOutputAsync(command, output, ct);
}

internal sealed class DefinitionsList : JobsProcessor
{
    public DefinitionsList(IServiceProvider services) : base(services, "list", "Lists the jobs defined at runtime: name, kind, origin and state")
    {
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [Param("q", "Text in the name, title or description"), JsonParam(), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var result = await Service.ListAsync(caller, PageQuery(page, Text(command, "q")), ct);
        if (Flag(command, "json")) return Json(output, result);
        var items = result["items"]!.AsArray();
        if (items.Count == 0)
        {
            output.Info("No jobs defined at runtime.");
            return 0;
        }
        output.Table(
            items.Select(j => new object?[] { (string?)j!["name"], (string?)j["title"] ?? "", (string?)j["kind"], (string?)j["origin"], (bool)j["enabled"]! ? "enabled" : "disabled" }).ToList(),
            [Col.Code("Name"), Col.Text("Title"), Col.Text("Kind"), Col.Text("Origin"), Col.Status("State", new() { ["enabled"] = CliTones.Success, ["disabled"] = CliTones.Muted })],
            new CliTableOptions { Page = page, Total = (int)result["total"]!, RowCommand = row => $"jobs definitions show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class DefinitionsShow : JobsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public DefinitionsShow(IServiceProvider services) : base(services, "show", "One job defined at runtime (--yaml prints its YAML)")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [Param("yaml", "Print the definition as YAML", CommandParameterType.Boolean), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var view = await Service.GetAsync(caller, NameOf(command, "jobs definitions show <name>"), ct);
        if (Flag(command, "yaml"))
        {
            var yaml = await Service.ToYamlAsync(caller, new JsonArray(view.Name), null, ct);
            if (Flag(command, "json")) return Json(output, new JsonObject { ["yaml"] = yaml });
            output.Text(yaml.TrimEnd('\n'));
        }
        else if (Flag(command, "json")) Json(output, view.ToJson());
        else
        {
            output.Text($"{view.Name} ({view.Origin}, {view.Kind}, revision {view.Revision}{(view.DefinitionVersion != null ? $", version {view.DefinitionVersion}" : "")}, {(view.Enabled ? "enabled" : "disabled")})");
            output.Text(view.Definition.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        return 0;
    }
}

internal sealed class DefinitionsCreate : JobsProcessor
{
    public DefinitionsCreate(IServiceProvider services) : base(services, "create", "Creates the jobs of YAML or JSON text (all or none; fails when a name exists)")
    {
        RequiredPermissions = [JobsPermissions.Edit];
        Parameters = [DefinitionParam(), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        try
        {
            var yaml = Text(command, "definition");
            var result = await Service.ImportYamlAsync(caller, yaml == null ? null : JsonValue.Create(yaml), null, ct);
            if (Flag(command, "json")) return Json(output, result);
            foreach (var j in result["definitions"]!.AsArray()) output.Success($"{(string?)j!["name"]} created.");
            return 0;
        }
        catch (JobDefinitionException ex) when (!Flag(command, "json") && PrintYamlErrors(output, ex))
        {
            output.Error("Error: nothing was created");
            return 1;
        }
    }
}

internal sealed class DefinitionsUpdate : JobsProcessor
{
    public DefinitionsUpdate(IServiceProvider services) : base(services, "update", "Replaces the definition of a job with YAML or JSON text of one job (every save is a version)")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Edit];
        Parameters = [DefinitionParam(), Param("expected-revision", "The revision you read (default: the current one)", CommandParameterType.Number), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        try
        {
            var name = NameOf(command, "jobs definitions update <name> --definition <yaml>");
            var current = await Service.GetAsync(caller, name, ct);
            var yaml = Text(command, "definition");
            var read = Service.YamlRead(caller, yaml == null ? null : JsonValue.Create(yaml));
            if (read.Errors.Count > 0) throw JobDefinitionException.InvalidYaml(read.Errors);
            if (read.Jobs.Count != 1) throw JobDefinitionException.InvalidField("definition", "definition must hold exactly one job");
            var revision = Text(command, "expected-revision");
            var expected = revision == null ? current.Revision : double.TryParse(revision, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
            var view = await Service.UpdateAsync(caller, name, read.Jobs[0].Definition, double.IsNaN(expected) ? null : JsonValue.Create(expected), ct);
            if (Flag(command, "json")) return Json(output, view.ToJson());
            output.Success($"{view.Name} updated (revision {view.Revision}, version {view.DefinitionVersion}).");
            return 0;
        }
        catch (JobDefinitionException ex) when (!Flag(command, "json") && PrintYamlErrors(output, ex))
        {
            return 1;
        }
    }
}

internal sealed class DefinitionsDelete : JobsProcessor
{
    public DefinitionsDelete(IServiceProvider services) : base(services, "delete", "Deletes a job defined at runtime (needs --yes); its run history stays")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Edit];
        Parameters = [YesParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "jobs definitions delete <name> --yes");
        if (!Flag(command, "yes")) throw new ArgumentException($"this deletes the job {name}: add --yes to confirm");
        await Service.RemoveAsync(caller, name, ct);
        output.Success($"{name} deleted.");
        return 0;
    }
}

internal sealed class DefinitionsTest : JobsProcessor
{
    public DefinitionsTest(IServiceProvider services) : base(services, "test", "Runs a job now, outside its schedule, and prints its log (exit 1 unless it completed); --params <json> gives its parameters")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Manage];
        Parameters = [ParamsParam(), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var values = ParamsOf(command);
        var result = await Service.TestAsync(caller, NameOf(command, "jobs definitions test <name> [--params <json>]"), values, ct);
        if (Flag(command, "json")) Json(output, result.ToJson());
        else
        {
            foreach (var l in result.Logs) output.Text($"{l.Timestamp} {l.Level,-7} {l.Message}");
            var summary = $"Test run: {result.Status} in {result.Duration} ms{(result.Error != null ? $" - {result.Error}" : "")}";
            if (result.Status == "completed") output.Success(summary);
            else output.Error(summary);
        }
        return result.Status == "completed" ? 0 : 1;
    }
}

internal sealed class DefinitionsVersions : JobsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public DefinitionsVersions(IServiceProvider services) : base(services, "versions", "The saved versions of a job, newest first")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [JsonParam(), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var result = await Service.VersionsAsync(caller, NameOf(command, "jobs definitions versions <name>"), PageQuery(page), ct);
        if (Flag(command, "json")) return Json(output, result);
        output.Table(
            result["items"]!.AsArray().Select(v => new object?[] { (int)v!["version"]!, (string?)v["savedAt"], (string?)v["savedBy"] ?? "", (string?)v["note"] ?? "" }).ToList(),
            [Col.Number("Version"), Col.DateTime("Saved"), Col.Text("By"), Col.Text("Note")],
            new CliTableOptions { Page = page, Total = (int)result["total"]! });
        return 0;
    }
}

internal sealed class DefinitionsRestore : JobsProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public DefinitionsRestore(IServiceProvider services) : base(services, "restore", "Saves an earlier version of a job as a new version (jobs definitions restore <name> <version>)")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Edit];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var name = NameOf(command, "jobs definitions restore <name> <version>");
        if (!int.TryParse(Positionals(command).Skip(1).FirstOrDefault(), out var version)) throw new ArgumentException("name the version: jobs definitions restore <name> <version>");
        var view = await Service.RestoreAsync(caller, name, version, ct);
        if (Flag(command, "json")) return Json(output, view.ToJson());
        output.Success($"{name} restored from version {version} (now version {view.DefinitionVersion}).");
        return 0;
    }
}

internal sealed class DefinitionsCheck : JobsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public DefinitionsCheck(IServiceProvider services) : base(services, "check", "Checks YAML text and lists the problems as line:column code message; nothing is saved (exit 1 when there are any)")
    {
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [DefinitionParam(), JsonParam()];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var yaml = Text(command, "definition");
        var result = Service.YamlCheck(caller, yaml == null ? null : JsonValue.Create(yaml));
        var errors = result["errors"]!.AsArray();
        if (Flag(command, "json")) Json(output, result);
        else if (errors.Count == 0) output.Success($"{result["jobs"]!.AsArray().Count} job(s) read, no problems.");
        else foreach (var e in errors) output.Error($"{e!["line"]}:{e["column"]} {e["code"]} {e["message"]}");
        return Task.FromResult(errors.Count == 0 ? 0 : 1);
    }
}

internal sealed class DefinitionsImport : JobsProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public DefinitionsImport(IServiceProvider services) : base(services, "import", "Imports the jobs of YAML or JSON text, all or none (--overwrite replaces a job of the same name)")
    {
        RequiredPermissions = [JobsPermissions.Edit];
        Parameters = [DefinitionParam(), Param("overwrite", "Replace a job of the same name", CommandParameterType.Boolean), JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        try
        {
            var yaml = Text(command, "definition");
            var result = await Service.ImportYamlAsync(caller, yaml == null ? null : JsonValue.Create(yaml), JsonValue.Create(Flag(command, "overwrite")), ct);
            if (Flag(command, "json")) return Json(output, result);
            foreach (var j in result["definitions"]!.AsArray()) output.Success($"{(string?)j!["name"]} imported (revision {j["revision"]}).");
            return 0;
        }
        catch (JobDefinitionException ex) when (!Flag(command, "json") && PrintYamlErrors(output, ex))
        {
            output.Error("Error: nothing was imported");
            return 1;
        }
    }
}

internal sealed class DefinitionsExport : JobsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public DefinitionsExport(IServiceProvider services) : base(services, "export", "Prints a job as YAML (--json: { yaml })")
    {
        TakesValue();
        RequiredPermissions = [JobsPermissions.Read];
        Parameters = [JsonParam()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
    {
        var yaml = await Service.ToYamlAsync(caller, new JsonArray(NameOf(command, "jobs definitions export <name>")), null, ct);
        if (Flag(command, "json")) return Json(output, new JsonObject { ["yaml"] = yaml });
        output.Text(yaml.TrimEnd('\n'));
        return 0;
    }
}
