using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using static Qodalis.Server.Services.DataCommandArgs;
using static Qodalis.Server.Services.DataCommandOutput;

namespace Qodalis.Server.Services;

/// <summary>Exit codes of the <c>data</c> command: success, failure or refusal, confirmation required or a mistake in the command line.</summary>
public static class DataCommandExit
{
    /// <summary>The command did what was asked.</summary>
    public const int Ok = 0;

    /// <summary>A failure or a refusal (any error code of the executor, an unknown source or object, a missing permission, ...).</summary>
    public const int Failed = 1;

    /// <summary>The request changes data and was not run (it needs <c>--confirm &lt;token&gt;</c>), or the command line is wrong.</summary>
    public const int Usage = 2;
}

/// <summary>What every sub-command of <c>data</c> is given.</summary>
internal sealed class DataEnv
{
    public required DataExplorerFacade Facade { get; init; }
    public required CliProcessCommand Command { get; init; }
    public required ICliOutput Output { get; init; }
    public required DataCall Call { get; init; }
    public required IReadOnlyList<string> Positionals { get; init; }
    public required bool Json { get; init; }

    /// <summary>What the sources administration commands share (the manager, the caller's permissions, the audit log).</summary>
    public Qodalis.Server.DataSources.DataExplorerSourcesApi? Sources { get; init; }

    /// <summary>
    /// Ends an operation: <c>--json</c> prints the REST answer, otherwise <paramref name="render"/> writes the success; a failure is its
    /// code and message (exit 1), a request that needs confirmation its statements and token (exit 2).
    /// </summary>
    public int Finish(DataAnswer answer, Action<JsonObject> render)
    {
        // A refused argument is a mistake in the command line (2), like a missing one
        var exit = answer.Ok ? DataCommandExit.Ok
            : answer.Confirmation != null || answer.ErrorCode == "invalid_argument" ? DataCommandExit.Usage
            : DataCommandExit.Failed;
        if (Json)
        {
            Output.Text(DataCommandText.Json(answer.Body ?? answer.Data));
            return exit;
        }
        if (answer.Ok)
        {
            render(answer.Data);
            return DataCommandExit.Ok;
        }
        if (answer.Confirmation != null)
        {
            WriteConfirmation(Output, answer, Command);
            return DataCommandExit.Usage;
        }
        WriteFailure(Output, answer);
        return exit;
    }

    /// <summary>The first positionals as the named arguments; a missing one is a usage error.</summary>
    public string[] Need(params string[] names)
    {
        if (Positionals.Count < names.Length) throw new DataUsageException($"Give {string.Join(" ", names.Select(n => $"<{n}>"))}.");
        return [.. Positionals.Take(names.Length)];
    }

    /// <summary>The text of a query: the words after the named arguments, joined as typed.</summary>
    public string QueryText(int skip, string flagName = "query")
    {
        var given = Text(Command, flagName);
        var words = Positionals.Skip(skip).ToList();
        if (given != null && words.Count > 0) throw new DataUsageException($"Give the text as arguments or with --{flagName}, not both.");
        var result = given ?? string.Join(' ', words);
        if (string.IsNullOrWhiteSpace(result)) throw new DataUsageException("Give the query text.");
        return result;
    }
}

internal sealed record DataLeafSpec(string Command, string Description, string Usage, Func<DataEnv, Task<int>> Run)
{
    public string[]? Aliases { get; init; }
    public string? Documentation { get; init; }
    public CliCommandParameterDescriptor[]? Parameters { get; init; }
    public required CliCommandExample[] Examples { get; init; }
}

/// <summary>One sub-command: the call is made as the calling user; a usage mistake is exit code 2, anything unexpected exit code 1.</summary>
internal sealed class DataLeaf : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly DataLeafSpec _spec;
    private readonly Func<DataExplorerFacade?> _facade;
    private readonly string _path;
    private readonly Dictionary<string, string> _declared;

    private readonly Func<Qodalis.Server.DataSources.DataExplorerSourcesApi?> _sources;

    public DataLeaf(DataLeafSpec spec, Func<DataExplorerFacade?> facade, string path, Func<Qodalis.Server.DataSources.DataExplorerSourcesApi?>? sources = null)
    {
        _sources = sources ?? (() => null);
        _spec = spec;
        _facade = facade;
        _path = path;
        Command = spec.Command;
        Description = spec.Description;
        Aliases = spec.Aliases;
        Documentation = $"Usage: data {path} {spec.Usage}\n\n{spec.Documentation ?? spec.Description}";
        Parameters = [.. spec.Parameters ?? [], DataCommandProcessor.JsonParam];
        _declared = DeclaredNames(Parameters);
        Examples = spec.Examples;
        AcceptsRawInput = true;
        Module = "data";
    }

    public override string Command { get; set; }
    public override string Description { get; set; }

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var facade = _facade();
        var json = Bool(command, "json");
        Dictionary<string, object>? typedArgs = null;
        int Usage(string message)
        {
            if (json) output.Text(DataCommandText.Json(new JsonObject { ["error"] = message, ["errorCode"] = "usage" }));
            else
            {
                output.Error(DataCommandText.Safe(message));
                output.Info($"Usage: data {_path} {_spec.Usage}");
            }
            return DataCommandExit.Usage;
        }
        if (facade == null)
        {
            output.Error("The data explorer is not available on this server.");
            return DataCommandExit.Failed;
        }
        try
        {
            if (GaveYes(command))
                throw new DataUsageException("--yes does not exist on the server: a statement that changes data runs only with --confirm <token> of the answer that listed it.");
            // An option the sub-command does not declare is a mistake (`--max-row`), never ignored: the request would run with other limits than were asked
            var (unknown, args) = CheckOptions(command, _declared);
            if (unknown.Count > 0) throw new DataUsageException($"unknown option {string.Join(", ", unknown)}");
            typedArgs = command.Args;
            command.Args = args;
            var env = new DataEnv
            {
                Facade = facade,
                Command = command,
                Output = output,
                Call = new DataCall(facade.CurrentCaller(), cancellationToken),
                Positionals = QdValueHelpers.GetPositionals(command),
                Json = json,
                Sources = _sources(),
            };
            return await _spec.Run(env);
        }
        catch (DataUsageException ex)
        {
            return Usage(ex.Message);
        }
        catch (Exception ex)
        {
            // Never a credential of a connection string in an error
            var message = DataCommandText.Safe(DataExplorerSecrets.Scrub(ex is OperationCanceledException ? "The request was cancelled." : ex.Message));
            if (json) output.Text(DataCommandText.Json(new JsonObject { ["error"] = message }));
            else output.Error(message);
            return DataCommandExit.Failed;
        }
        finally
        {
            if (typedArgs != null) command.Args = typedArgs;
        }
    }
}

/// <summary>The saved queries group of <c>data</c>.</summary>
internal sealed class DataSavedProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public DataSavedProcessor(IEnumerable<ICliCommandProcessor> processors)
    {
        Processors = processors;
        Examples = [new CliCommandExample("data saved list", "The saved queries you may see")];
        Module = "data";
    }

    public override string Command { get; set; } = "saved";
    public override string Description { get; set; } = "Saved queries: list, show, create, update, delete, run";

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (DataCommandProcessor.RefuseUnknownInGroup(command, output, "data saved <sub-command>") is { } refused) return Task.FromResult(refused);
        output.Info("Saved queries: data saved list | show <id> | create <name> <text...> | update <id> | delete <id> | run <id>");
        return Task.FromResult(DataCommandExit.Ok);
    }
}

/// <summary>
/// The <c>data</c> server command: the data explorer's operations for anything that runs server commands (the web terminal through
/// <c>/api/v1/qd/execute</c>, scripts, an agent), without the browser-side <c>data-explorer</c> plugin. Every sub-command calls the one
/// function of the <see cref="DataExplorerFacade"/> that the matching <c>data_*</c> MCP tool calls, as the calling user, so permissions,
/// rate limit, allowed objects, masking, read-only rules and audit are the REST routes'. Output is output v2 (tables with the column
/// types, key-value blocks, code); <c>--json</c> prints exactly the JSON the matching REST route answers. Exit codes: 0 success, 1 failure
/// or refusal, 2 confirmation required or usage error. A statement that changes data runs only with <c>--confirm &lt;token&gt;</c> of the
/// answer that listed it (there is no <c>--yes</c>). The data explorer registers it whenever it is added.
/// </summary>
public sealed class DataCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <summary>The permission the command needs (the routes ask the same of a caller).</summary>
    public const string QueryPermission = "data:query";

    /// <summary>The MCP tool each sub-command path stands for (the coverage test holds both lists to each other).</summary>
    public static readonly IReadOnlyDictionary<string, string> Tools = new Dictionary<string, string>
    {
        ["sources"] = "data_sources",
        ["schema"] = "data_schema",
        ["objects"] = "data_objects",
        ["describe"] = "data_describe",
        ["count"] = "data_count",
        ["browse"] = "data_browse",
        ["query"] = "data_query",
        ["explain"] = "data_explain",
        ["cancel"] = "data_cancel",
        ["export"] = "data_export",
        ["relations"] = "data_relations",
        ["access"] = "data_access",
        ["saved list"] = "data_saved_list",
        ["saved show"] = "data_saved_get",
        ["saved create"] = "data_saved_create",
        ["saved update"] = "data_saved_update",
        ["saved delete"] = "data_saved_delete",
        ["saved run"] = "data_saved_run",
    };

    internal static readonly CliCommandParameterDescriptor JsonParam = Param("json", "Print exactly the JSON the REST route answers", CommandParameterType.Boolean);

    private static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String,
        string[]? aliases = null, object? defaultValue = null, string[]? allowed = null, string[]? examples = null) =>
        new() { Name = name, Description = description, Type = type, Aliases = aliases, DefaultValue = defaultValue, AllowedValues = allowed, Examples = examples };

    private static readonly CliCommandParameterDescriptor ParamParam = Param("param",
        "A query parameter: name=value (text) or name:type=value (types: " + string.Join(", ", DataExplorerParameterTypes.Names) + "); repeat for several. Exact numbers travel as text, with their type",
        examples: ["id:integer=9007199254740993", "price:decimal=12345678901234567890", "name=Ada"]);
    private static readonly CliCommandParameterDescriptor RequestIdParam = Param("request-id", "A name for this run, so `data cancel <id>` can stop it");
    private static readonly CliCommandParameterDescriptor ConfirmParam = Param("confirm", "The token of the answer that listed what a statement would change (single use, 5 minutes); runs exactly that request");
    private static readonly CliCommandParameterDescriptor StatementParam = Param("statement", "For a script: the number of the statement to run (from 0), or all (default)");
    private static readonly CliCommandParameterDescriptor MaxRowsParam = Param("max-rows", "At most this many rows (can only lower the source cap)", CommandParameterType.Number);
    private static readonly CliCommandParameterDescriptor QueryParam = Param("query", "The query text, instead of writing it after the source");
    private static readonly CliCommandParameterDescriptor PageParam = Param("page", "Page number, from 1", CommandParameterType.Number);
    private static readonly CliCommandParameterDescriptor SizeParam = Param("size", "Rows or items per page", CommandParameterType.Number);
    private static readonly CliCommandParameterDescriptor CursorParam = Param("cursor", "Continue after this cursor (sources that page by cursor): the next cursor of the previous answer");

    private static JsonObject Args(params (string Key, JsonNode? Value)[] items)
    {
        var args = new JsonObject();
        foreach (var (key, value) in items)
            if (value != null) args[key] = value;
        return args;
    }

    private static string? S(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToString();

    private static bool Is(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Initializes the command over the facade the server shares.</summary>
    /// <param name="facade">Resolved on every call (the sources may be added after the command is made).</param>
    public DataCommandProcessor(Func<DataExplorerFacade?> facade, Func<Qodalis.Server.DataSources.DataExplorerSourcesApi?>? sources = null)
    {
        Processors = Leaves(facade, sources ?? (() => null));
        Module = "data";
        Icon = "🔍";
        RequiredPermissions = [QueryPermission];
        Documentation =
            "The data explorer from the server's command line: what scripts and agents that run server commands use (the browser-side data-explorer plugin runs in the browser and talks to the HTTP API). "
            + "Every sub-command runs as you, with the permissions, row cap, allowed objects, masking and read-only rules of the REST API. Add --json for exactly the REST JSON. "
            + "Exit codes: 0 done, 1 failed or refused, 2 a write needs confirmation (re-run with --confirm <token>) or the command line is wrong.\n\n"
            + "Sub-commands: sources (and sources list|types|add|set|rm for those who hold data:admin), schema, objects, describe, count, browse, query, explain, cancel, export, relations, access, saved list|show|create|update|delete|run.";
        Examples =
        [
            new CliCommandExample("data sources", "The sources you may use"),
            new CliCommandExample("data query main \"select count(*) as n from users\" --json", "Run a query, print the REST JSON"),
        ];
    }

    /// <inheritdoc />
    public override string Command { get; set; } = "data";

    /// <inheritdoc />
    public override string Description { get; set; } = "Work with the server's data sources: sources, schema, objects, query, browse, export, saved queries";

    /// <summary>The <c>data_*</c> tools are the sub-commands, with structured answers: the command tree makes no tools of its own (no <c>data_saved_show</c> next to <c>data_saved_get</c>).</summary>
    public override bool? ExposeToMcp { get; set; } = false;

    /// <summary><c>data</c> alone lists the sub-commands.</summary>
    /// <summary>The group commands (<c>data</c>, <c>data saved</c>) only list their sub-commands, so <c>--json</c> is the one option they know.</summary>
    internal static int? RefuseUnknownInGroup(CliProcessCommand command, ICliOutput output, string usage)
    {
        var (unknown, _) = CheckOptions(command, DeclaredNames([JsonParam]));
        if (unknown.Count == 0) return null;
        var message = $"unknown option {string.Join(", ", unknown)}";
        if (Bool(command, "json")) output.Text(DataCommandText.Json(new JsonObject { ["error"] = message, ["errorCode"] = "usage" }));
        else
        {
            output.Error(DataCommandText.Safe(message));
            output.Info($"Usage: {usage}");
        }
        return DataCommandExit.Usage;
    }

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (RefuseUnknownInGroup(command, output, "data <sub-command>") is { } refused) return Task.FromResult(refused);
        output.Info("Usage: data <sub-command>. Sub-commands: " + string.Join(", ", Processors!.Select(p => p.Command)) + ". Run `help data` for the details.");
        return Task.FromResult(DataCommandExit.Ok);
    }

    private static List<ICliCommandProcessor> Leaves(Func<DataExplorerFacade?> facade, Func<Qodalis.Server.DataSources.DataExplorerSourcesApi?> sourcesApi)
    {
        DataLeaf Make(DataLeafSpec spec, string prefix = "") => new(spec, facade, $"{prefix}{spec.Command}", sourcesApi);

        var sources = Make(new DataLeafSpec("sources", "List the data sources you may use", "[--json]", async env =>
            env.Finish(await env.Facade.SourcesAsync(env.Call), data =>
            {
                var list = data["sources"] as JsonArray ?? [];
                if (list.Count == 0)
                {
                    env.Output.Info("No data sources.");
                    return;
                }
                WriteTable(env.Output, ["Name", "Language", "Kind", "Read-only", "Row cap", "Capabilities", "Description"],
                    [.. list.OfType<JsonObject>().Select(s => new object?[]
                    {
                        CellOf(s["name"]),
                        S(s["dialect"]) is { Length: > 0 } dialect ? $"{S(s["language"])} ({dialect})" : CellOf(s["language"]),
                        CellOf(s["kind"]),
                        s["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out var readOnly) ? readOnly : true,
                        CellOf(s["maxRows"]),
                        (s["capabilities"] as JsonObject)?.Where(c => Truthy(c.Value)).Select(c => c.Key).ToArray() ?? [],
                        CellOf(s["description"]),
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Bool, CliColumnTypes.Number, CliColumnTypes.Tags, CliColumnTypes.Text]);
            }))
        {
            Examples = [new("data sources", "The sources, their language, kind, capabilities and row cap"), new("data sources --json", "The same as the GET /sources JSON")],
        });
        sources.Processors = [.. DataSourcesAdminLeaves.Make((spec, prefix) => Make(spec, prefix))];

        var schema = Make(new DataLeafSpec("schema", "The tables (or collections) of a source and their columns", "<source> [--json]", async env =>
        {
            var source = env.Need("source")[0];
            return env.Finish(await env.Facade.SchemaAsync(Args(("source", source)), env.Call), data =>
            {
                var tables = data["tables"] as JsonArray ?? [];
                WriteTable(env.Output, ["Name", "Type", "Columns"],
                    [.. tables.OfType<JsonObject>().Select(t => new object?[]
                    {
                        S(t["namespace"]) is { Length: > 0 } ns ? DataCommandText.Cell($"{ns}.{S(t["name"])}") : CellOf(t["name"]),
                        CellOf(t["type"]),
                        (t["columns"] as JsonArray ?? []).OfType<JsonObject>().Select(c =>
                            DataCommandText.Cell($"{S(c["name"])} {S(c["type"])}{(Is(c["primaryKey"]) ? " PK" : "")}{(c["nullable"] is JsonValue n && n.TryGetValue<bool>(out var nullable) && !nullable ? " NOT NULL" : "")}")).ToArray(),
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Tags]);
            });
        })
        {
            Examples = [new("data schema main", "Every allowed table of the source main with its columns")],
        });

        var objects = Make(new DataLeafSpec("objects", "List the objects of a source: tables, views, collections, keys or indices",
            "<source> [--search <text>] [--namespace <name>] [--kind <type>] [--page <n>] [--size <n>] [--cursor <c>] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var kind = Text(env.Command, "kind");
            var args = Args(("source", source), ("namespace", Text(env.Command, "namespace")), ("q", Text(env.Command, "search", "q")),
                ("page", Whole(env.Command, "page")), ("size", Whole(env.Command, "size")), ("cursor", Text(env.Command, "cursor")));
            return env.Finish(await env.Facade.ObjectsAsync(args, env.Call), data =>
            {
                var items = (data["items"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(o => kind == null || string.Equals(S(o["type"]), kind, StringComparison.OrdinalIgnoreCase)).ToList();
                WriteTable(env.Output, ["Name", "Namespace", "Type", "Rows"],
                    [.. items.Select(o => new object?[]
                    {
                        CellOf(o["label"] ?? o["name"]),
                        CellOf(o["namespace"]),
                        S(o["subtype"]) is { Length: > 0 } subtype ? DataCommandText.Cell($"{S(o["type"])} ({subtype})") : CellOf(o["type"]),
                        CellOf(o["rows"]),
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Number]);
                var total = data["total"] != null ? $" of {data["total"]}" : "";
                var next = S(data["nextCursor"]) is { Length: > 0 } cursor ? $" | next: --cursor {DataCommandText.Cell(cursor)}" : "";
                env.Output.Info($"{items.Count} object{(items.Count == 1 ? "" : "s")}{total}{next}");
            });
        })
        {
            Documentation = "List the objects of a source, filtered by its allowed objects. --search matches the name, --namespace narrows to a schema or database. --kind keeps only objects of that type (table, view, collection, key, index) among the page that came back.",
            Parameters =
            [
                Param("search", "Only objects whose name contains this text", aliases: ["q"]),
                Param("namespace", "Only objects of this schema or database"),
                Param("kind", "Only objects of this type (table, view, collection, key, index); applied to the page"),
                PageParam, SizeParam, CursorParam,
            ],
            Examples = [new("data objects main --search user --size 20", "The first 20 objects whose name contains \"user\"")],
        });

        var describe = Make(new DataLeafSpec("describe", "Describe one object: fields, indexes, references, properties and a sample", "<source> <object> [--json]", async env =>
        {
            var need = env.Need("source", "object");
            return env.Finish(await env.Facade.DescribeAsync(Args(("source", need[0]), ("object", need[1])), env.Call), data =>
            {
                var o = data["object"] as JsonObject ?? [];
                var head = new Dictionary<string, object?>
                {
                    ["Object"] = DataCommandText.Cell(S(o["label"] ?? o["name"]) ?? need[1]),
                    ["Type"] = DataCommandText.Cell(S(o["type"]) ?? string.Empty),
                };
                if (S(o["namespace"]) is { Length: > 0 } ns) head["Namespace"] = DataCommandText.Cell(ns);
                env.Output.KeyValue(head);
                WriteTable(env.Output, ["Field", "Type", "Key", "Nullable", "Default", "References", "Masked"],
                    [.. (data["fields"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new object?[]
                    {
                        CellOf(f["name"]), CellOf(f["type"]), CellOf(f["key"]), CellOf(f["nullable"]), CellOf(f["default"]),
                        f["references"] is JsonObject r ? DataCommandText.Cell($"{S(r["object"])}.{S(r["field"])}") : null,
                        Is(f["masked"]),
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Bool, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Bool]);
                var indexes = (data["indexes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (indexes.Count > 0)
                {
                    env.Output.Heading("Indexes", 2);
                    WriteTable(env.Output, ["Name", "Fields", "Unique", "Primary"],
                        [.. indexes.Select(i => new object?[] { CellOf(i["name"]), TagsOf(i["fields"]), Is(i["unique"]), Is(i["primary"]) })],
                        [CliColumnTypes.Text, CliColumnTypes.Tags, CliColumnTypes.Bool, CliColumnTypes.Bool]);
                }
                var references = (data["references"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (references.Count > 0)
                {
                    env.Output.Heading("References", 2);
                    WriteTable(env.Output, ["Name", "Fields", "Object", "Its fields"],
                        [.. references.Select(r => new object?[] { CellOf(r["name"]), TagsOf(r["fields"]), CellOf(r["object"]), TagsOf(r["referencedFields"]) })],
                        [CliColumnTypes.Text, CliColumnTypes.Tags, CliColumnTypes.Text, CliColumnTypes.Tags]);
                }
                var properties = (data["properties"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (properties.Count > 0)
                    env.Output.KeyValue(properties.ToDictionary(p => DataCommandText.Cell(S(p["name"]) ?? string.Empty), p => (object?)DataCommandText.Cell(S(p["value"]) ?? string.Empty)));
                if (data["sample"] is JsonObject sample)
                {
                    env.Output.Heading("Sample", 2);
                    WriteSet(env.Output, sample);
                }
            });
        })
        {
            Examples = [new("data describe main users", "The fields, indexes and foreign keys of users")],
        });

        var count = Make(new DataLeafSpec("count", "Count the rows of an object (exact, or an estimate: the answer says which)", "<source> <object> [--json]", async env =>
        {
            var need = env.Need("source", "object");
            return env.Finish(await env.Facade.CountAsync(Args(("source", need[0]), ("object", need[1])), env.Call), data =>
                env.Output.KeyValue(new Dictionary<string, object?>
                {
                    ["Object"] = DataCommandText.Cell(S(data["object"]) ?? string.Empty),
                    ["Count"] = new CliTyped(Long(data["count"]), CliColumnTypes.Number),
                    ["Estimated"] = CliTyped.Bool(Is(data["estimated"])),
                }));
        })
        {
            Examples = [new("data count main users", "How many rows users has")],
        });

        var browse = Make(new DataLeafSpec("browse", "Read a page of rows of an object, without writing a query",
            "<source> <object> [--fields a,b] [--sort <field> [--desc]] [--page <n>] [--size <n>] [--cursor <c>] [--request-id <id>] [--json]", async env =>
        {
            var need = env.Need("source", "object");
            var fields = Text(env.Command, "fields");
            if (fields != null && env.Json) throw new DataUsageException("--fields cannot be used with --json (the JSON is the whole answer).");
            var sort = Text(env.Command, "sort");
            var args = Args(("source", need[0]), ("object", need[1]), ("page", Whole(env.Command, "page")), ("size", Whole(env.Command, "size")),
                ("cursor", Text(env.Command, "cursor")), ("requestId", Text(env.Command, "request-id", "requestId")));
            if (sort != null)
            {
                var sortArgs = new JsonObject { ["field"] = sort };
                if (Bool(env.Command, "desc")) sortArgs["descending"] = true;
                args["sort"] = sortArgs;
            }
            return env.Finish(await env.Facade.BrowseAsync(args, env.Call), data =>
            {
                var set = data;
                if (fields != null && data["columns"] is JsonArray names)
                {
                    var all = names.Select(n => S(n) ?? string.Empty).ToList();
                    var wanted = fields.Split(',').Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
                    var missing = wanted.Where(f => !all.Contains(f)).ToList();
                    if (missing.Count > 0) throw new DataUsageException($"--fields: no such column: {string.Join(", ", missing)} (the columns are {string.Join(", ", all)}).");
                    var at = wanted.Select(f => all.IndexOf(f)).ToList();
                    set = (JsonObject)data.DeepClone();
                    set["columns"] = new JsonArray(wanted.Select(f => (JsonNode?)f).ToArray());
                    if (data["columnTypes"] is JsonArray types) set["columnTypes"] = new JsonArray(at.Select(i => types[i]?.DeepClone()).ToArray());
                    set["rows"] = new JsonArray((data["rows"] as JsonArray ?? []).Select(row => (JsonNode?)new JsonArray(at.Select(i => (row as JsonArray)?[i]?.DeepClone()).ToArray())).ToArray());
                }
                WriteSet(env.Output, set);
                var bits = new List<string>();
                if (data["page"] != null) bits.Add($"page {data["page"]}");
                bits.Add($"size {data["size"]}");
                if (data["total"] != null) bits.Add($"{data["total"]} in total");
                if (S(data["nextCursor"]) is { Length: > 0 } cursor) bits.Add($"next: --cursor {DataCommandText.Cell(cursor)}");
                env.Output.Info(string.Join(" | ", bits));
            });
        })
        {
            Documentation = "Read a page of an object. --sort names a field data describe lists (--desc sorts descending). --fields shows only those columns (not with --json, which prints the whole answer).",
            Parameters =
            [
                Param("fields", "Show only these columns (comma separated)"),
                Param("sort", "Sort by this field"),
                Param("desc", "Sort descending", CommandParameterType.Boolean),
                PageParam, SizeParam, CursorParam, RequestIdParam,
            ],
            Examples =
            [
                new("data browse main users --sort created --desc --size 20", "The 20 newest users"),
                new("data browse main users --fields id,email --page 2", "Two columns of the second page"),
            ],
        });

        var query = Make(new DataLeafSpec("query", "Run a query or a script against a source",
            "<source> <text...> [--param name[:type]=value ...] [--max-rows <n>] [--statement <n|all>] [--request-id <id>] [--confirm <token>] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var args = Args(("source", source), ("query", env.QueryText(1)));
            AddRunArguments(env.Command, args);
            return env.Finish(await env.Facade.ExecuteAsync(args, env.Call), data => WriteResult(env.Output, data));
        })
        {
            Documentation =
                "Run a query or a script. The source's read-only rule, allowed objects, masked columns, row cap and rate limit apply. A statement that changes data is NOT run on the first call: the answer lists what it would change and a token, and the exit code is 2. "
                + "Run the same command again with --confirm <token> (the identical source, text and parameters) to run it; the token is single use and valid for 5 minutes. There is no --yes. Write the text in quotes when it holds characters the terminal reads (quotes, ;, --).",
            Parameters = [QueryParam, ParamParam, MaxRowsParam, StatementParam, RequestIdParam, ConfirmParam],
            Examples =
            [
                new("data query main \"select id, name from users where id = @id\" --param id:integer=42", "A query with a typed parameter"),
                new("data query main \"delete from sessions where expired = 1\"", "A write: answers the statements and a token (exit code 2)"),
                new("data query main \"delete from sessions where expired = 1\" --confirm <token>", "Runs it, with the token of the first answer"),
            ],
        });

        var explain = Make(new DataLeafSpec("explain", "Show the execution plan of a query without running it",
            "<source> <text...> [--param name[:type]=value ...] [--request-id <id>] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var args = Args(("source", source), ("query", env.QueryText(1)), ("requestId", Text(env.Command, "request-id", "requestId")));
            var (parameters, types) = ParseParameters(env.Command);
            if (parameters != null) args["parameters"] = parameters;
            if (types != null) args["parameterTypes"] = types;
            return env.Finish(await env.Facade.ExplainAsync(args, env.Call), data =>
            {
                if (S(data["format"]) == "tree" && data["plan"] is JsonObject plan) env.Output.Tree([PlanNode(plan)]);
                else if (S(data["text"]) is { } text) env.Output.Code(DataCommandText.Safe(text), null, "Plan");
                else env.Output.Json(data["raw"]?.DeepClone() ?? JsonValue.Create("null")!);
            });
        })
        {
            Parameters = [QueryParam, ParamParam, RequestIdParam],
            Examples = [new("data explain main \"select * from users where email = @e\" --param e=a@x.io", "The plan of one query")],
        });

        var cancel = Make(new DataLeafSpec("cancel", "Stop a running request of yours by its request id", "<requestId> [--json]", async env =>
        {
            var requestId = env.Need("requestId")[0];
            return env.Finish(await env.Facade.CancelAsync(Args(("requestId", requestId)), env.Call),
                data => env.Output.Success($"Cancelled request {DataCommandText.Cell(S(data["requestId"]) ?? string.Empty)}."));
        })
        {
            Examples = [new("data cancel report-1", "Stops the query started with --request-id report-1")],
        });

        var export = Make(new DataLeafSpec("export", "Export the rows of a query or an object as csv, json or ndjson text",
            "<source> (<text...> | --object <name>) [--format csv|json|ndjson] [--max-rows <n>] [--param name[:type]=value ...] [--request-id <id>] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var obj = Text(env.Command, "object");
            var args = Args(("source", source), ("format", Text(env.Command, "format") ?? "csv"), ("maxRows", Whole(env.Command, "max-rows", "maxRows")),
                ("requestId", Text(env.Command, "request-id", "requestId")));
            if (obj != null) args["object"] = obj;
            else args["query"] = env.QueryText(1);
            var (parameters, types) = ParseParameters(env.Command);
            if (parameters != null) args["parameters"] = parameters;
            if (types != null) args["parameterTypes"] = types;
            if (obj != null && env.Positionals.Count > 1) throw new DataUsageException("Give a query or --object, not both.");
            return env.Finish(await env.Facade.ExportTextAsync(args, env.Call), data =>
            {
                var rows = Long(data["rows"]) ?? 0;
                env.Output.Code(DataCommandText.Safe(S(data["content"]) ?? string.Empty), S(data["format"]), $"{rows} row{(rows == 1 ? "" : "s")} as {S(data["format"])}");
                if (Is(data["truncated"]))
                    env.Output.Warning($"Cut: more rows exist than the {data["maxRows"]} asked for (or than the source's export limit). Raise --max-rows (at most 10000) or use the HTTP export route.");
            });
        })
        {
            Documentation =
                "Writes the content as the command's output, at most --max-rows rows (default 1000, at most 10000; the source's own export limit and export permission apply) and says when it was cut. "
                + "Large exports belong to the HTTP export route (POST /api/qd/data-explorer/export), which streams a file. With --json the answer is { source, format, rows, truncated, maxRows, content }.",
            Parameters =
            [
                Param("object", "Export all rows of this object instead of a query"),
                Param("format", "csv (default), json or ndjson", defaultValue: "csv", allowed: ["csv", "json", "ndjson"]),
                Param("max-rows", "Most rows to return, 1 to 10000 (default 1000)", CommandParameterType.Number),
                QueryParam, ParamParam, RequestIdParam,
            ],
            Examples =
            [
                new("data export main \"select id, email from users\" --format csv --max-rows 100", "The first 100 rows as CSV text"),
                new("data export main --object users --format ndjson", "A whole object (up to 1000 rows) as NDJSON"),
            ],
        });

        var relations = Make(new DataLeafSpec("relations", "The objects of a relational source with their fields and the foreign keys among them",
            "<source> [--namespace <name>] [--search <text>] [--limit <n>] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var args = Args(("source", source), ("namespace", Text(env.Command, "namespace")), ("q", Text(env.Command, "search", "q")), ("limit", Whole(env.Command, "limit")));
            return env.Finish(await env.Facade.RelationsAsync(args, env.Call), data =>
            {
                var objects = (data["objects"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                WriteTable(env.Output, ["Object", "Type", "Fields"],
                    [.. objects.Select(o =>
                    {
                        var fields = (o["fields"] as JsonArray ?? []).OfType<JsonObject>()
                            .Select(f => DataCommandText.Cell($"{S(f["name"])} {S(f["type"])}{(S(f["key"]) is { Length: > 0 } key ? $" {key}" : "")}")).ToList();
                        if (Long(o["moreFields"]) is > 0 and var extra) fields.Add($"+{extra} more");
                        return new object?[]
                        {
                            S(o["namespace"]) is { Length: > 0 } ns ? DataCommandText.Cell($"{ns}.{S(o["name"])}") : CellOf(o["name"]),
                            CellOf(o["type"]),
                            fields.ToArray(),
                        };
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Tags]);
                var list = (data["relations"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (list.Count > 0)
                {
                    env.Output.Heading("Relations", 2);
                    string End(JsonNode? side) => side is JsonObject s ? DataCommandText.Cell($"{S(s["object"])} ({string.Join(", ", TagsOf(s["fields"]))})") : string.Empty;
                    WriteTable(env.Output, ["From", "To", "On delete", "On update"],
                        [.. list.Select(r => new object?[] { End(r["from"]), End(r["to"]), CellOf(r["onDelete"]), CellOf(r["onUpdate"]) })]);
                }
                var total = Long(data["total"]) ?? objects.Count;
                env.Output.Info($"{objects.Count} of {total} object{(total == 1 ? "" : "s")}{(Is(data["truncated"]) ? " (cut: raise --limit or narrow with --search)" : "")}, {list.Count} relation{(list.Count == 1 ? "" : "s")}");
            });
        })
        {
            Parameters =
            [
                Param("namespace", "Only objects of this schema"),
                Param("search", "Only objects whose name contains this text", aliases: ["q"]),
                Param("limit", "Most objects to list, 1 to 500 (default 200)", CommandParameterType.Number),
            ],
            Examples = [new("data relations main --namespace public", "The tables of the schema public and how they reference each other")],
        });

        var access = Make(new DataLeafSpec("access", "Who a source connects as and what that database account may do",
            "<source> [--search <text>] [--page <n>] [--size <n>] [--refresh] [--json]", async env =>
        {
            var source = env.Need("source")[0];
            var args = Args(("source", source), ("q", Text(env.Command, "search", "q")), ("page", Whole(env.Command, "page")), ("size", Whole(env.Command, "size")));
            args["refresh"] = Bool(env.Command, "refresh");
            return env.Finish(await env.Facade.AccessAsync(args, env.Call), data =>
            {
                var account = data["account"] as JsonObject ?? [];
                var server = data["server"] as JsonObject ?? [];
                var summary = data["summary"] as JsonObject ?? [];
                var entries = new Dictionary<string, object?> { ["Account"] = DataCommandText.Cell(S(account["name"]) ?? string.Empty) };
                if (S(account["host"]) is { Length: > 0 } host) entries["Host"] = DataCommandText.Cell(host);
                if (S(account["database"]) is { Length: > 0 } database) entries["Database"] = DataCommandText.Cell(database);
                if (account["superuser"] != null) entries["Superuser"] = CliTyped.Bool(Is(account["superuser"]));
                entries["Server"] = DataCommandText.Cell($"{S(server["product"])} {S(server["version"])}".Trim());
                entries["Read"] = S(summary["read"]) ?? string.Empty;
                entries["Write"] = S(summary["write"]) ?? string.Empty;
                entries["DDL"] = S(summary["ddl"]) ?? string.Empty;
                entries["Admin"] = S(summary["admin"]) ?? string.Empty;
                env.Output.KeyValue(entries);
                // Present only for a caller with data:manage
                if (data["roles"] is JsonArray roles) env.Output.KeyValue(new Dictionary<string, object?> { ["Roles"] = string.Join(", ", roles.Select(r => DataCommandText.Cell(S(r) ?? string.Empty))) });
                var objects = ((data["objects"] as JsonObject)?["items"] as JsonArray ?? []).OfType<JsonObject>();
                WriteTable(env.Output, ["Object", "Privileges"],
                    [.. objects.Select(o => new object?[]
                    {
                        S(o["namespace"]) is { Length: > 0 } ns ? DataCommandText.Cell($"{ns}.{S(o["object"])}") : CellOf(o["object"]),
                        TagsOf(o["privileges"]),
                    })],
                    [CliColumnTypes.Text, CliColumnTypes.Tags]);
                if (data["grants"] is JsonArray { Count: > 0 } grants) env.Output.Code(DataCommandText.Safe(string.Join('\n', grants.Select(g => S(g)))), null, "Grants");
                foreach (var note in data["notes"] as JsonArray ?? []) env.Output.Info(DataCommandText.Safe(DataExplorerSecrets.Scrub(S(note) ?? string.Empty)));
            });
        })
        {
            Documentation = "A summary (read, write, ddl, admin) and the privileges per object. The grants and roles are included only for a caller with the data:manage permission. The answer is cached for 60 seconds; --refresh reads the account again.",
            Parameters =
            [
                Param("search", "Only objects whose name contains this text", aliases: ["q"]),
                PageParam, SizeParam,
                Param("refresh", "Read the account again instead of the cached answer", CommandParameterType.Boolean),
            ],
            Examples = [new("data access main", "The account the source main connects as and what it may do")],
        });

        // ── Saved queries ───────────────────────────────────────────

        void SavedWrite(JsonObject q, ICliOutput output)
        {
            var entries = new List<KeyValuePair<string, object?>>
            {
                new("Id", DataCommandText.Cell(S(q["id"]) ?? string.Empty)),
                new("Name", DataCommandText.Cell(S(q["name"]) ?? string.Empty)),
                new("Source", DataCommandText.Cell(S(q["source"]) ?? $"any ({S(q["language"])})")),
                new("Shared", CliTyped.Bool(Is(q["shared"]))),
                new("Owner", DataCommandText.Cell(S(q["ownerName"]) ?? string.Empty)),
                new("Version", new CliTyped(Long(q["version"]), CliColumnTypes.Number)),
            };
            if (S(q["description"]) is { Length: > 0 } description) entries.Add(new("Description", DataCommandText.Cell(description)));
            entries.Add(new("Updated", new CliTyped(S(q["updatedAt"]), CliColumnTypes.DateTime)));
            output.KeyValue(entries);
            output.Code(DataCommandText.Safe(S(q["query"]) ?? string.Empty), S(q["language"]) ?? "sql", "Query");
            if (q["parameters"] is JsonObject { Count: > 0 } parameters) output.Json(parameters.DeepClone());
        }

        var savedFlags = new[]
        {
            Param("source", "The source the query runs on"),
            Param("language", "The language (sql, json, redis, elasticsearch), for a query not tied to a source"),
            Param("description", "What the query is for"),
            Param("shared", "Share with everyone who may use the source (needs data:manage)", CommandParameterType.Boolean),
            ParamParam,
        };

        var savedList = Make(new DataLeafSpec("list", "List the saved queries you may see",
            "[--scope mine|shared|all] [--source <name>] [--search <text>] [--page <n>] [--size <n>] [--json]", async env =>
        {
            var args = Args(("scope", Text(env.Command, "scope")), ("source", Text(env.Command, "source")), ("q", Text(env.Command, "search", "q")),
                ("page", Whole(env.Command, "page")), ("size", Whole(env.Command, "size")));
            return env.Finish(await env.Facade.SavedListAsync(args, env.Call), data =>
            {
                var items = (data["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                WriteTable(env.Output, ["Id", "Name", "Source", "Shared", "Owner", "Updated", "Version"],
                    [.. items.Select(q => new object?[]
                    {
                        CellOf(q["id"]), CellOf(q["name"]), DataCommandText.Cell(S(q["source"]) ?? $"any ({S(q["language"])})"), Is(q["shared"]),
                        CellOf(q["ownerName"]), CellOf(q["updatedAt"]), CellOf(q["version"]),
                    })],
                    [CliColumnTypes.Code, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Bool, CliColumnTypes.Text, CliColumnTypes.DateTime, CliColumnTypes.Number]);
                var total = Long(data["total"]) ?? items.Count;
                env.Output.Info($"{items.Count} of {total} saved quer{(total == 1 ? "y" : "ies")}");
            });
        })
        {
            Parameters =
            [
                Param("scope", "mine, shared or all (default)", defaultValue: "all", allowed: ["mine", "shared", "all"]),
                Param("source", "Only queries of this source"),
                Param("search", "Only queries whose name or text contains this", aliases: ["q"]),
                PageParam, SizeParam,
            ],
            Examples = [new("data saved list --scope mine", "Your own saved queries")],
        }, "saved ");

        var savedShow = Make(new DataLeafSpec("show", "Show one saved query: its text, source, default parameters, owner and version", "<id> [--json]", async env =>
        {
            var id = env.Need("id")[0];
            return env.Finish(await env.Facade.SavedGetAsync(Args(("id", id)), env.Call), data => SavedWrite(data, env.Output));
        })
        {
            Aliases = ["get"],
            Examples = [new("data saved show 3f2a", "One saved query")],
        }, "saved ");

        var savedCreate = Make(new DataLeafSpec("create", "Save a query under a name (private to you unless --shared, which needs data:manage)",
            "<name> <text...> [--source <name>] [--language <l>] [--description <t>] [--shared] [--param name=value ...] [--json]", async env =>
        {
            var name = env.Need("name")[0];
            var (parameters, _) = ParseParameters(env.Command);
            var args = Args(("name", name), ("query", env.QueryText(1)));
            args["source"] = Text(env.Command, "source");
            if (Text(env.Command, "language") is { Length: > 0 } language) args["language"] = language;
            if (Text(env.Command, "description") is { } description) args["description"] = description;
            if (parameters != null) args["parameters"] = parameters;
            if (Flag(env.Command, "shared") != null) args["shared"] = Bool(env.Command, "shared");
            return env.Finish(await env.Facade.SavedCreateAsync(args, env.Call), data =>
            {
                env.Output.Success("Saved.");
                SavedWrite(data, env.Output);
            });
        })
        {
            Documentation = "Saves a query. --param values become the default parameters of the saved query (text, or name:json=... / name:boolean=...). Give --source, or --language for a query any source of that language may run.",
            Parameters = [.. savedFlags, QueryParam],
            Examples = [new("data saved create \"Active users\" \"select * from users where active = 1\" --source main", "A private saved query")],
        }, "saved ");

        var savedUpdate = Make(new DataLeafSpec("update", "Change a saved query (the fields you give replace the saved ones; a shared query needs data:manage)",
            "<id> [--name <n>] [--query <text>] [--source <name>] [--clear-source] [--language <l>] [--description <t>] [--shared|--shared false] [--param name=value ...] [--expected-version <n>] [--json]", async env =>
        {
            var id = env.Need("id")[0];
            var current = await env.Facade.SavedGetAsync(Args(("id", id)), env.Call);
            if (!current.Ok) return env.Finish(current, _ => { });
            var q = current.Data;
            var (parameters, _) = ParseParameters(env.Command);
            var source = Text(env.Command, "source");
            var body = new JsonObject
            {
                ["id"] = id,
                ["version"] = Whole(env.Command, "expected-version", "expectedVersion", "version") ?? q["version"]?.DeepClone(),
                ["name"] = Text(env.Command, "name") ?? q["name"]?.DeepClone(),
                ["description"] = Text(env.Command, "description") ?? q["description"]?.DeepClone(),
                ["source"] = Bool(env.Command, "clear-source") ? null : source ?? S(q["source"]),
                ["language"] = Text(env.Command, "language") ?? q["language"]?.DeepClone(),
                ["query"] = Text(env.Command, "query") ?? q["query"]?.DeepClone(),
                ["parameters"] = (JsonNode?)parameters ?? q["parameters"]?.DeepClone(),
                ["shared"] = Flag(env.Command, "shared") != null ? Bool(env.Command, "shared") : q["shared"]?.DeepClone(),
            };
            return env.Finish(await env.Facade.SavedUpdateAsync(body, env.Call), data =>
            {
                env.Output.Success("Updated.");
                SavedWrite(data, env.Output);
            });
        })
        {
            Documentation = "Reads the saved query, replaces the fields you give and saves it with the version you read (--expected-version, default the one just read; --version is accepted as an alias, but clients keep a global --version flag, so prefer --expected-version). When someone changed it meanwhile the answer is a version_conflict error that holds the current query.",
            Parameters =
            [
                Param("name", "The new name"),
                Param("query", "The new query text"),
                Param("clear-source", "Make the query not tied to a source (then it needs a language)", CommandParameterType.Boolean),
                Param("expected-version", "The version you read (default: the current one); a different current version fails with version_conflict", CommandParameterType.Number, aliases: ["version"]),
                .. savedFlags,
            ],
            Examples = [new("data saved update 3f2a --query \"select 1\" --expected-version 4", "Changes the text; fails with version_conflict when the query is at another version")],
        }, "saved ");

        var savedDelete = Make(new DataLeafSpec("delete", "Delete a saved query for good (a shared query needs data:manage)", "<id> [--json]", async env =>
        {
            var id = env.Need("id")[0];
            return env.Finish(await env.Facade.SavedDeleteAsync(Args(("id", id)), env.Call),
                data => env.Output.Success($"Deleted saved query {DataCommandText.Cell(S(data["id"]) ?? string.Empty)}."));
        })
        {
            Examples = [new("data saved delete 3f2a", "Deletes the saved query")],
        }, "saved ");

        var savedRun = Make(new DataLeafSpec("run", "Run a saved query by its id or --name, with values for its parameters",
            "(<id> | --name <name>) [--source <name>] [--param name[:type]=value ...] [--max-rows <n>] [--statement <n|all>] [--request-id <id>] [--confirm <token>] [--json]", async env =>
        {
            var name = Text(env.Command, "name");
            var id = env.Positionals.Count > 0 ? env.Positionals[0] : null;
            if ((name == null) == (id == null)) throw new DataUsageException("Give either the <id> or --name of the saved query.");
            var args = new JsonObject();
            if (name != null) args["name"] = name;
            else args["id"] = id;
            if (Text(env.Command, "source") is { Length: > 0 } source) args["source"] = source;
            AddRunArguments(env.Command, args);
            return env.Finish(await env.Facade.SavedRunAsync(args, env.Call), data => WriteResult(env.Output, data));
        })
        {
            Documentation = "Runs like data query (the same confirmation rule: a statement that changes data answers a token and exit code 2, then --confirm <token>). --param values replace the defaults saved with the query.",
            Parameters =
            [
                Param("name", "The saved query's name, when you do not have its id"),
                Param("source", "The source to run on, for a query not tied to one"),
                ParamParam, MaxRowsParam, StatementParam, RequestIdParam, ConfirmParam,
            ],
            Examples =
            [
                new("data saved run 3f2a --param since:datetime=2026-01-01", "Runs the saved query with a typed parameter"),
                new("data saved run --name \"Active users\"", "By name"),
            ],
        }, "saved ");

        var saved = new DataSavedProcessor([savedList, savedShow, savedCreate, savedUpdate, savedDelete, savedRun]);
        return [sources, schema, objects, describe, count, browse, query, explain, cancel, export, relations, access, saved];
    }

    private static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        _ => true,
    };

    private static CliTreeNode PlanNode(JsonObject n) => new()
    {
        Label = DataCommandText.Cell($"{S(n["label"])}{(S(n["detail"]) is { Length: > 0 } detail ? $" {detail}" : "")}{(n["cost"] != null ? $" (cost {n["cost"]})" : "")}{(n["rows"] != null ? $" (rows {n["rows"]})" : "")}"),
        Children = [.. (n["children"] as JsonArray ?? []).OfType<JsonObject>().Select(PlanNode)],
    };
}
