using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Expressions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The definition of an action written as YAML or JSON text (the terminal and MCP take text): the spec's YAML uses <c>continue_on_error</c> and <c>expect_status</c> in <c>run</c>, the
/// JSON of the API the camelCase ones; both are accepted.
/// </summary>
public static class FlowActionText
{
    public const int MaxBytes = 256 * 1024;

    private sealed class Reader : Qodalis.Server.Definitions.YamlTreeReader
    {
        public (List<JsonNode> Documents, List<Qodalis.Server.Definitions.YamlProblem> Errors) Run(string text)
        {
            var documents = ReadDocuments(text, MaxBytes, root => ToJson(root) ?? JsonValue.Create(""));
            return (documents, DistinctErrors());
        }
    }

    public static JsonObject Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw FlowsException.InvalidField("definition", "name the definition: YAML or JSON text");
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxBytes) throw new FlowsException(413, "too_large", "the definition is at most 256 KB");
        var (documents, errors) = new Reader().Run(text);
        if (errors.Count > 0) throw new FlowsException(400, "invalid_yaml", $"the definition is not valid YAML or JSON: {errors[0].Message}");
        if (documents.Count != 1 || documents[0] is not JsonObject map) throw FlowsException.InvalidField("definition", "the definition must be a map");
        return FlowActionModel.Normalize(map);
    }
}

internal abstract class FlowActionsProcessor : FlowsProcessor
{
    protected FlowActionsProcessor(IServiceProvider services, string command, string description) : base(services, command, description)
    {
    }

    protected FlowActionsService Actions => Services.GetRequiredService<FlowActionsService>();

    protected static string ActionName(CliProcessCommand command, string usage) =>
        Positionals(command).FirstOrDefault() ?? throw new FlowsException(400, "invalid_input", $"name the action: {usage}");

    protected static CliCommandParameterDescriptor DefinitionParam() => Param("definition", "The action as YAML or JSON text", CommandParameterType.String, required: true);

    /// <summary>A refused definition is a line per issue and "nothing was saved".</summary>
    protected static async Task<int> SavingAsync(ICliOutput output, Func<Task<int>> save)
    {
        try
        {
            return await save();
        }
        catch (FlowsException ex) when (ex.Code == "invalid_definition")
        {
            foreach (var issue in ex.Details?["issues"] as JsonArray ?? [])
                output.Error($"{(issue?["field"] is { } f && FlowExpression.ToText(f).Length > 0 ? FlowExpression.ToText(f) : "(definition)")}: {issue?["message"]}");
            output.Error("Error: nothing was saved");
            return 1;
        }
    }
}

/// <summary><c>flows actions list | show | create | update | delete | test</c>.</summary>
internal sealed class FlowsActionsCommand : FlowActionsProcessor
{
    public FlowsActionsCommand(IServiceProvider services) : base(services, "actions", "Custom actions: step types defined without code (list, show, create, update, delete, test)")
    {
        RequiredPermissions = [FlowsPermissions.Read];
        Parameters = [JsonParam()];
        Processors = [new ActionsList(services), new ActionsShow(services), new ActionsCreate(services), new ActionsUpdate(services), new ActionsDelete(services), new ActionsTest(services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) =>
        new ActionsList(Services).HandleOutputAsync(command, output, ct);

    private sealed class ActionsList : FlowActionsProcessor
    {
        public ActionsList(IServiceProvider services) : base(services, "list", "Lists the custom actions: name, title, group, origin and revision")
        {
            RequiredPermissions = [FlowsPermissions.Read];
            Parameters = [JsonParam(), .. QdPaging.Parameters()];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var result = await Actions.ListAsync(caller, new FlowQuery { Size = "100" }, ct);
            if (Flag(command, "json")) return Json(output, result);
            output.Table(
                result.Items.Select(a => new object?[] { a.Name, a.Title, a.Group, a.Origin, a.Revision }).ToList(),
                [Col.Code("Name"), Col.Text("Title"), Col.Text("Group"), Col.Text("Origin"), Col.Number("Revision")],
                new CliTableOptions { RowCommand = row => $"flows actions show {((object?[])row)[0]}" });
            return 0;
        }
    }

    private sealed class ActionsShow : FlowActionsProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public ActionsShow(IServiceProvider services) : base(services, "show", "Shows a custom action and its definition")
        {
            TakesValue();
            RequiredPermissions = [FlowsPermissions.Read];
            Parameters = [JsonParam()];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var action = await Actions.GetAsync(caller, ActionName(command, "flows actions show <name>"), ct);
            if (Flag(command, "json")) return Json(output, action);
            output.KeyValue(new List<KeyValuePair<string, object?>>
            {
                new("Name", action.Name), new("Step type", action.Type), new("Title", action.Title), new("Group", action.Group), new("Origin", action.Origin), new("Revision", action.Revision.ToString()), new("Permissions", string.Join(", ", FlowActionModel.PermissionsOf(action.Definition)) is { Length: > 0 } granted ? granted : "(none)"),
            });
            output.Text(action.Definition.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
    }

    private sealed class ActionsCreate : FlowActionsProcessor
    {
        public ActionsCreate(IServiceProvider services) : base(services, "create", "A custom action is a reusable step, not a flow (to create a flow use flows_import). Creates a custom action from YAML or JSON text")
        {
            RequiredPermissions = [FlowsPermissions.Edit];
            Parameters = [DefinitionParam(), JsonParam()];
        }

        protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) => SavingAsync(output, async () =>
        {
            var created = await Actions.CreateAsync(caller, new FlowActionRequest { Definition = FlowActionText.Parse(Text(command, "definition")) }, ct);
            if (Flag(command, "json")) return Json(output, created);
            output.Success($"{created.Name} created (step type {created.Type}).");
            return 0;
        });
    }

    private sealed class ActionsUpdate : FlowActionsProcessor
    {
        public ActionsUpdate(IServiceProvider services) : base(services, "update", "Replaces the definition of a custom action (the name cannot change)")
        {
            TakesValue();
            RequiredPermissions = [FlowsPermissions.Edit];
            Parameters = [DefinitionParam(), JsonParam()];
        }

        protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct) => SavingAsync(output, async () =>
        {
            var name = ActionName(command, "flows actions update <name> --definition <yaml|json>");
            var current = await Actions.GetAsync(caller, name, ct);
            var updated = await Actions.UpdateAsync(caller, name, new FlowActionRequest { Definition = FlowActionText.Parse(Text(command, "definition")), ExpectedRevision = JsonValue.Create(current.Revision) }, ct);
            if (Flag(command, "json")) return Json(output, updated);
            output.Success($"{updated.Name} updated (revision {updated.Revision}).");
            return 0;
        });
    }

    private sealed class ActionsDelete : FlowActionsProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public ActionsDelete(IServiceProvider services) : base(services, "delete", "Deletes a custom action (needs --yes; --force also when flows use it)")
        {
            TakesValue();
            RequiredPermissions = [FlowsPermissions.Edit];
            Parameters = [YesParam(), Param("force", "Delete even when flows use it", CommandParameterType.Boolean)];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var name = ActionName(command, "flows actions delete <name> --yes [--force]");
            if (!Flag(command, "yes")) throw new ArgumentException($"this deletes {name}: add --yes to confirm");
            await Actions.RemoveAsync(caller, name, Flag(command, "force"), ct);
            output.Success($"{name} is deleted.");
            return 0;
        }
    }

    private sealed class ActionsTest : FlowActionsProcessor
    {
        public ActionsTest(IServiceProvider services) : base(services, "test", "Runs a custom action once as you with --input <json> (nothing is stored); exit code 1 when it fails")
        {
            TakesValue();
            RequiredPermissions = [FlowsPermissions.Run];
            Parameters = [Param("input", "The inputs as JSON: --input '{\"name\":\"Ana\"}'"), JsonParam()];
        }

        protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal caller, CancellationToken ct)
        {
            var name = ActionName(command, "flows actions test <name> --input <json>");
            JsonNode? input = null;
            if (Text(command, "input") is { } raw)
            {
                try
                {
                    input = JsonNode.Parse(raw);
                }
                catch (System.Text.Json.JsonException)
                {
                    throw new FlowsException(400, "invalid_input", "--input must be JSON");
                }
            }
            var result = await Actions.TestAsync(caller, name, input, ct);
            if (Flag(command, "json")) output.Text(result.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            else if (result.Status == "completed")
            {
                output.Success($"{name}: completed in {result.DurationMs} ms");
                output.Text($"Output: {FlowExpression.CompactJson(result.Output)}");
            }
            else
            {
                output.Error($"{name}: failed in {result.DurationMs} ms");
                output.Error($"Error {result.Error?["code"]}: {result.Error?["message"]}");
            }
            return result.Status == "completed" ? 0 : 1;
        }
    }
}
