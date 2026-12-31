using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>
/// The tools for jobs defined at runtime: <c>jobs_definitions_list</c>, <c>_get</c>, <c>_schema</c>, <c>_check_yaml</c> (<c>jobs:read</c>), <c>_save</c> and <c>_delete</c>
/// (<c>jobs:edit</c>) and <c>_test</c> (<c>jobs:manage</c>). Every call goes through <see cref="JobDefinitionsService"/> as the caller: its permissions and audit apply.
/// </summary>
public sealed class JobDefinitionsMcpToolProvider(IServiceProvider services) : IMcpToolProvider
{
    // Resolved when a tool is listed or called: the providers are built with the container the service's own dependencies come from
    private JobDefinitionsService Jobs => services.GetRequiredService<JobDefinitionsService>();

    public string? Feature => "jobs";

    /// <summary>The reading of the arguments of <c>jobs_definitions_save</c>, the call's and the preview's: the definition given, else the one job of the YAML.</summary>
    private JsonNode? ReadDefinition(QdPrincipal caller, JsonObject args)
    {
        var definition = args["definition"]?.DeepClone();
        if (definition == null && args["yaml"] is JsonValue y && y.TryGetValue<string>(out var text))
        {
            var read = Jobs.YamlRead(caller, JsonValue.Create(text));
            if (read.Errors.Count > 0) throw JobDefinitionException.InvalidYaml(read.Errors);
            if (read.Jobs.Count != 1) throw JobDefinitionException.InvalidField("yaml", "yaml must hold exactly one job");
            definition = read.Jobs[0].Definition;
        }
        return definition;
    }

    private async Task<QdToolPreview> SavePreviewAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        try
        {
            var caller = context.Principal ?? JobDefinitionsService.SystemCaller;
            var definition = ReadDefinition(caller, args);
            var expected = args["expectedRevision"] is JsonValue e && e.TryGetValue<double>(out var rev) ? (int?)(int)rev : null;
            var (checkedDefinition, warnings, current) = await Jobs.CheckSaveAsync(caller, definition, expected, ct);
            var name = (checkedDefinition["name"] as JsonValue)?.GetValue<string>() ?? "";
            var before = current == null ? "" : await Jobs.ToYamlAsync(caller, new JsonArray(name), null, ct);
            var after = await Jobs.ToYamlAsync(caller, null, checkedDefinition, ct);
            CliServerOutput check = warnings.Count > 0
                ? new CalloutOutput { Tone = "warning", Title = "The job is valid, with warnings", Value = string.Join('\n', warnings.Select(w => $"{w.Field}: {w.Message} ({w.Code})")) }
                : new CalloutOutput { Tone = "success", Value = $"The job {name} is valid" };
            return new QdToolPreview([check, DiffBlock.Of(before, after, "yaml")]);
        }
        catch (JobDefinitionException ex)
        {
            var body = ex.ToBody();
            var errors = (body["errors"] ?? body["issues"]) as JsonArray;
            var detail = errors is { Count: > 0 }
                ? "\n" + string.Join('\n', errors.OfType<JsonObject>().Select(x =>
                    $"{(x["line"] != null ? $"{x["line"]}:{x["column"] ?? 1} " : x["field"] != null ? $"{x["field"]}: " : "")}{x["message"]?.GetValue<string>() ?? x["code"]?.GetValue<string>()}"))
                : "";
            return new QdToolPreview([new CalloutOutput { Tone = "danger", Value = ex.Message + detail }]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new QdToolPreview([new CalloutOutput { Tone = "danger", Value = ex.Message }]);
        }
    }

    private static McpToolResult Result(JsonObject value, string? text = null) =>
        McpToolResult.Ok(text ?? value.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), value);

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, QdPrincipal, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, context.Principal ?? JobDefinitionsService.SystemCaller, ct);
            }
            catch (JobDefinitionException ex)
            {
                var body = ex.ToBody();
                return new McpToolResult { Text = body.ToJsonString(), Structured = body, IsError = true };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private static string? Whole(JsonObject args, string key) => McpSchema.GetInt64(args, key)?.ToString();

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        var name = McpSchema.Property("string", "The job name (or id def:<name>)");
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "jobs_definitions_list",
                Description = "Lists the jobs defined at runtime (name, title, kind, origin, enabled, revision), filtered by text",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["q"] = McpSchema.Property("string", "Text in the name, title or description"),
                    ["page"] = McpSchema.Property("integer", null, JsonValue.Create(1)),
                    ["size"] = McpSchema.Property("integer", "Rows per page (1-100)", JsonValue.Create(20)),
                }),
                RequiredPermissions = [JobsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await Jobs.ListAsync(caller, new JobQuery { Q = McpSchema.GetString(args, "q"), Page = Whole(args, "page"), Size = Whole(args, "size") }, ct))),
            },
            new()
            {
                Name = "jobs_definitions_get",
                Description = "One job defined at runtime with its definition and revision (yaml: true adds its YAML)",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone(), ["yaml"] = McpSchema.Property("boolean", "Also answer the YAML text") }, "name"),
                RequiredPermissions = [JobsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var view = (await Jobs.GetAsync(caller, McpSchema.GetString(args, "name") ?? "", ct)).ToJson();
                    if (McpSchema.GetBoolean(args, "yaml") == true) view["yaml"] = await Jobs.ToYamlAsync(caller, new JsonArray(view["name"]!.GetValue<string>()), null, ct);
                    return Result(view);
                }),
            },
            new()
            {
                Name = "jobs_definitions_schema",
                Description = "The JSON Schema of a job written as YAML, and the kinds a job may run on this server (command, http, flow and the flows step types) with the settings of each. Read it before writing a job",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [JobsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller, ct) => Task.FromResult(Result(Jobs.Schema(caller)))),
            },
            new()
            {
                Name = "jobs_definitions_check_yaml",
                Description = "Reads YAML (or JSON) text as jobs and answers the jobs it gives and the problems with line and column; nothing is saved",
                InputSchema = McpSchema.Object(new JsonObject { ["yaml"] = McpSchema.Property("string", "The job document(s)") }, "yaml"),
                RequiredPermissions = [JobsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded((args, caller, ct) => Task.FromResult(Result(Jobs.YamlCheck(caller, args["yaml"]?.DeepClone())))),
            },
            new()
            {
                Name = "jobs_definitions_save",
                Description = "Creates a job, or replaces it when it exists (every save is a version): give `definition` (an object) or `yaml` (one job). Check the YAML first with jobs_definitions_check_yaml",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["definition"] = McpSchema.Property("object", "The definition as JSON (camelCase keys)"),
                    ["yaml"] = McpSchema.Property("string", "The definition as YAML, instead of definition"),
                    ["expectedRevision"] = McpSchema.Property("integer", "The revision you read, to replace a job"),
                }),
                RequiredPermissions = [JobsPermissions.Edit],
                PreviewAsync = SavePreviewAsync,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var definition = ReadDefinition(caller, args);
                    var wanted = (definition as JsonObject)?["name"] is JsonValue w && w.TryGetValue<string>(out var n) ? n : null;
                    var exists = false;
                    if (wanted != null)
                    {
                        try
                        {
                            await Jobs.GetAsync(caller, wanted, ct);
                            exists = true;
                        }
                        catch (JobDefinitionException)
                        {
                        }
                    }
                    if (!exists) return Result((await Jobs.CreateAsync(caller, definition, ct)).ToJson());
                    JsonNode? expected = args["expectedRevision"] is JsonValue e && e.TryGetValue<double>(out var rev) ? JsonValue.Create(rev) : JsonValue.Create((await Jobs.GetAsync(caller, wanted!, ct)).Revision);
                    return Result((await Jobs.UpdateAsync(caller, wanted!, definition, expected, ct)).ToJson());
                }),
            },
            new()
            {
                Name = "jobs_definitions_delete",
                Description = "Deletes a job defined at runtime (its run history stays)",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone() }, "name"),
                RequiredPermissions = [JobsPermissions.Edit],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var wanted = McpSchema.GetString(args, "name") ?? "";
                    await Jobs.RemoveAsync(caller, wanted, ct);
                    return Result(new JsonObject { ["ok"] = true, ["name"] = wanted }, "deleted");
                }),
            },
            new()
            {
                Name = "jobs_definitions_test",
                Description = "Runs a job now, outside its schedule and its history, as itself, and answers the finished run with its log (at most the job's timeout)",
                InputSchema = McpSchema.Object(new JsonObject { ["name"] = name.DeepClone(), ["params"] = McpSchema.Property("object", "The values of the job's parameters (defaults fill the rest)") }, "name"),
                RequiredPermissions = [JobsPermissions.Manage],
                CallAsync = Guarded(async (args, caller, ct) => Result((await Jobs.TestAsync(caller, McpSchema.GetString(args, "name") ?? "", args["params"]?.DeepClone(), ct)).ToJson())),
            },
        ];
        return Task.FromResult(tools);
    }
}
